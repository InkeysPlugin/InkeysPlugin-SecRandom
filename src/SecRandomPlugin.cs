// SecRandom 闪抽：在 Inkeys 主栏上放一个“闪抽”按钮，点击后通过 SecRandom 的自动化 IPC 执行一次快速抽取。
//
// 与 SecRandom 的通信用它的官方集成 SDK（NuGet 包 SecRandom.Integration.Client 1.2.0）：
//   快速抽取 = AutomationClient.DrawAsync(DrawChannel.Quick)，即 v2 方法 draw.quick.trigger（会真正执行一次抽取）；
//   状态确认 = AutomationClient.PingAsync，即 system.ping。
// 两者都走当前用户的命名管道 \\.\pipe\SecRandom_IPC_SecRandom_3F2A1B0E，每次调用新建一个连接。
// 要求桌面版 SecRandom 3.2.0 及以上、完成初始设置并开启自动化 IPC，与 Inkeys 同机同用户。
//
// 线程：
//   插件的回调（启动、点击、设置改动、定时器、退出）都在宿主给的插件工作线程上依次执行，不能阻塞。
//   IPC 调用放在线程池任务里，结果用 Post 送回工作线程后再改按钮。按钮状态与探测状态只在工作线程上读写；
//   “请求在途”两个标志由任务与工作线程共用，用 Interlocked/Volatile 访问。
//   每次发起抽取或确认都把代次加一，结果带着发起时的代次送回；代次已过期（之后又发起了别的请求，或探测已据管道消失
//   改过按钮）的结果直接丢弃。所以抽取在途时，早先发出的确认结果不会再改按钮。
//   后台任务最外层接住全部异常，不让任何异常成为未处理异常（宿主会把未处理异常归到本插件并禁用它）。
//
// 设置项（声明在 settings.json）：
//   disable-when-offline  开着时：每 3 秒只查管道是否存在（不建立连接，不打扰 SecRandom）；管道从无到有时、
//                         以及之后每 60 秒，用一次 2 秒超时的 PingAsync 确认自动化 IPC 已开启
//                         （ipc_disabled、oobe_required 都算不可用）。据此启用或禁用按钮。
//                         关着时：按钮始终可点，失败只写日志。
//
// 不用 PingAsync 做每 3 秒的探测：IPC 开着时每个请求都会在 SecRandom 的审计日志里追加一行。
using System.Globalization;
using System.Runtime.InteropServices;
using Inkeys.Plugin;
using SecRandom.Integration;
using SecRandom.Integration.Client;

namespace SecRandom.InkeysPlugin;

public sealed class SecRandomPlugin : PluginBase
{
	private const string PipePath = @"\\.\pipe\SecRandom_IPC_SecRandom_3F2A1B0E";
	private const string SettingDisableWhenOffline = "disable-when-offline";
	private const uint ProbeIntervalMs = 3000;
	private const long PingIntervalMs = 60_000;
	private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan DrawTimeout = TimeSpan.FromSeconds(5);
	private const int ShutdownWaitMs = 1000;
	private const int ErrorSemTimeout = 121; // ERROR_SEM_TIMEOUT

	// SecRandom 表示“本体在运行但现在不接受自动化请求”的两个错误码。
	private const string CodeIpcDisabled = "ipc_disabled";
	private const string CodeOobeRequired = "oobe_required";

	private enum Outcome
	{
		Success,     // 请求成功
		Unavailable, // SecRandom 未运行，或运行但关闭了自动化 IPC / 未完成初始设置
		Failed,      // 其他失败（超时、被拒绝等）：不据此改按钮
		Cancelled,   // Inkeys 正在退出
	}

	// 退出时取消全部后台请求。不 Dispose：退出等待超时后任务可能仍在引用它。
	private readonly CancellationTokenSource shutdown = new();

	private BarComponent? button;

	// 以下只在插件工作线程上读写。
	private ulong probeTimerId;
	private bool buttonEnabled = true;  // 宿主注册组件时默认可点
	private bool pipeSeen;              // 上一次探测时管道存在，且已为这一次出现做过（或正在做）确认
	private bool ipcAvailable;          // 最近一次确认的结果
	private long lastConfirmTick;       // 最近一次确认（Ping 或成功的抽取）的时刻，Environment.TickCount64
	private ulong generation;           // 结果的代次：每次发起抽取或确认、或探测据管道消失改按钮时加一
	private Task? drawTask;
	private Task? pingTask;

	// 后台任务与工作线程共用：1 表示请求在途。
	private int drawBusy;
	private int pingBusy;

	private bool Chinese => Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

	protected override void OnStartup()
	{
		bool chinese = Chinese;
		button = RegisterBarComponent("quick-draw",
			chinese ? "SecRandom 闪抽" : "SecRandom quick draw",
			chinese ? "闪抽" : "Quick draw",
			chinese ? "让 SecRandom 执行一次快速抽取。需要 SecRandom 3.2.0 或更高版本并开启自动化 IPC。"
				: "Asks SecRandom to perform one quick draw. Requires SecRandom 3.2.0 or later with automation IPC enabled.",
			"icons/quick-draw.svg", OnClick, out int error);
		if (button is null)
		{
			Log.Warn("注册主栏组件 quick-draw 失败，HRESULT = 0x" + error.ToString("X8", CultureInfo.InvariantCulture));
			return;
		}

		ApplyProbeSetting();
	}

	protected override void OnSettingChanged(string itemId)
	{
		if (itemId == SettingDisableWhenOffline)
			ApplyProbeSetting();
	}

	protected override void OnShutdown(ShutdownContext context)
	{
		CancelTimer(probeTimerId);
		probeTimerId = 0;
		// 取消进行中的抽取与确认，取消加等待合计最多 1 秒（远小于宿主留给退出回调的时间）：
		// Cancel 会同步执行已登记的取消回调，所以从它之前开始计时。
		long started = Environment.TickCount64;
		var pending = new List<Task>(2);
		if (drawTask is not null)
			pending.Add(drawTask);
		if (pingTask is not null)
			pending.Add(pingTask);
		try
		{
			shutdown.Cancel();
			int remaining = (int)Math.Max(0, ShutdownWaitMs - (Environment.TickCount64 - started));
			if (pending.Count != 0 && (remaining == 0 || !Task.WaitAll(pending.ToArray(), remaining)))
				Log.Warn("退出时仍有 SecRandom 请求没有结束，不再等待");
		}
		catch (Exception)
		{
			// 任务内部已接住全部异常，这里只是保险。
		}
	}

	// ---------------------------------------------------------------------
	// 点击与抽取
	// ---------------------------------------------------------------------

	private void OnClick(BarClick click)
	{
		if (Interlocked.CompareExchange(ref drawBusy, 1, 0) != 0)
		{
			Log.Info("上一次闪抽请求尚未结束，本次点击已忽略");
			return;
		}
		try
		{
			ulong current = ++generation;
			drawTask = Task.Run(() => DrawAsync(current));
		}
		catch (Exception)
		{
			Volatile.Write(ref drawBusy, 0);
			Log.Warn("创建闪抽任务失败");
		}
	}

	// 在线程池上执行一次快速抽取。日志服务与 Post 可以从任意线程调用。
	private async Task DrawAsync(ulong requestGeneration)
	{
		Outcome outcome = Outcome.Failed;
		try
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
			timeout.CancelAfter(DrawTimeout);
			try
			{
				// 快速抽取按 SecRandom 自己的设置执行，1.2 不接受参数覆盖，所以 options 传 null。
				await new AutomationClient().DrawAsync(DrawChannel.Quick, null, timeout.Token).ConfigureAwait(false);
				outcome = Outcome.Success;
				Log.Info("已请求 SecRandom 执行一次快速抽取");
			}
			catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
			{
				outcome = Outcome.Cancelled;
				Log.Info("Inkeys 正在退出，已取消进行中的闪抽请求");
			}
			catch (OperationCanceledException)
			{
				// 请求可能已经送达并执行，按文档不自动重试，也不据此判定 SecRandom 不可用。
				Log.Warn("闪抽请求在 5 秒内没有得到 SecRandom 的响应（超时）");
			}
			catch (TimeoutException)
			{
				// 客户端连接管道最多等 3 秒，超时说明 SecRandom 没有在运行。
				outcome = Outcome.Unavailable;
				Log.Warn("闪抽失败：连接 SecRandom 超时，SecRandom 可能没有在运行");
			}
			catch (AutomationException ex) when (IsUnavailableCode(ex.Code))
			{
				outcome = Outcome.Unavailable;
				Log.Warn("闪抽失败：" + DescribeUnavailable(ex.Code) + "（" + ex.Message + "）");
			}
			catch (AutomationException ex)
			{
				Log.Warn("闪抽失败：SecRandom 拒绝了请求（" + ex.Message + "）");
			}
			catch (Exception ex)
			{
				Log.Warn("闪抽失败：" + ex.GetType().Name + "：" + ex.Message);
			}
		}
		catch (Exception)
		{
			// 最外层保险：任何异常都不能逃出后台任务。
		}
		finally
		{
			Volatile.Write(ref drawBusy, 0);
		}
		try
		{
			Outcome result = outcome;
			_ = Post(() => OnDrawDone(result, requestGeneration));
		}
		catch (Exception)
		{
		}
	}

	// 回到工作线程：成功即确认可用；SecRandom 不可用时把按钮置灰（开关开着时），并让下一次探测重新确认。
	private void OnDrawDone(Outcome outcome, ulong requestGeneration)
	{
		// 之后又发起了别的请求或探测已改过按钮：这个结果已经过期。
		if (button is null || requestGeneration != generation || !DisableWhenOffline())
			return;
		if (outcome == Outcome.Success)
		{
			ipcAvailable = true;
			lastConfirmTick = Environment.TickCount64;
			SetButtonEnabled(true, "闪抽成功，按钮可用");
		}
		else if (outcome == Outcome.Unavailable)
		{
			ipcAvailable = false;
			pipeSeen = false;
			SetButtonEnabled(false, "SecRandom 当前不可用，按钮已禁用");
		}
	}

	// ---------------------------------------------------------------------
	// 探测
	// ---------------------------------------------------------------------

	private bool DisableWhenOffline() => GetSettingBool(SettingDisableWhenOffline, true);

	// 按“未运行时禁用按钮”的当前值开关探测定时器。
	private void ApplyProbeSetting()
	{
		if (button is null)
			return;
		if (DisableWhenOffline())
		{
			if (probeTimerId != 0)
				return;
			pipeSeen = false;
			Probe();
			probeTimerId = SetTimer(ProbeIntervalMs, true, Probe);
			if (probeTimerId == 0)
				Log.Warn("创建探测定时器失败，按钮状态不会随 SecRandom 是否可用而变化");
		}
		else
		{
			CancelTimer(probeTimerId);
			probeTimerId = 0;
			SetButtonEnabled(true, "已关闭“SecRandom 未运行时禁用按钮”，按钮始终可用");
		}
	}

	private void Probe()
	{
		// 请求在途时管道可能正被本插件占用，结果没有意义；确认在途时等它的结果。
		if (Volatile.Read(ref drawBusy) != 0 || Volatile.Read(ref pingBusy) != 0)
			return;
		if (!PipePresent())
		{
			++generation; // 管道已消失：此前发出、还没送回的结果都作废
			pipeSeen = false;
			ipcAvailable = false;
			SetButtonEnabled(false, "未检测到 SecRandom，按钮已禁用");
			return;
		}
		// 管道刚出现，或距上次确认已满 60 秒：确认自动化 IPC 是否开启，结果出来之前按钮保持原状。
		if (!pipeSeen || Environment.TickCount64 - lastConfirmTick >= PingIntervalMs)
		{
			pipeSeen = true;
			StartPing();
			return;
		}
		SetButtonEnabled(ipcAvailable, ipcAvailable ? "SecRandom 可用，按钮已启用" : "SecRandom 的自动化 IPC 不可用，按钮已禁用");
	}

	private void StartPing()
	{
		if (Interlocked.CompareExchange(ref pingBusy, 1, 0) != 0)
			return;
		lastConfirmTick = Environment.TickCount64;
		try
		{
			ulong current = ++generation;
			pingTask = Task.Run(() => PingAsync(current));
		}
		catch (Exception)
		{
			Volatile.Write(ref pingBusy, 0);
			Log.Warn("创建 SecRandom 状态确认任务失败");
		}
	}

	private async Task PingAsync(ulong requestGeneration)
	{
		Outcome outcome = Outcome.Failed;
		try
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
			timeout.CancelAfter(PingTimeout);
			try
			{
				await new AutomationClient().PingAsync(timeout.Token).ConfigureAwait(false);
				outcome = Outcome.Success;
			}
			catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
			{
				outcome = Outcome.Cancelled;
			}
			catch (AutomationException ex) when (IsUnavailableCode(ex.Code))
			{
				outcome = Outcome.Unavailable;
				Log.Info("SecRandom 在运行，但" + DescribeUnavailable(ex.Code));
			}
			catch (Exception ex)
			{
				// 超时、连接失败、响应异常：都按不可用处理，60 秒后（或管道重新出现时）再确认。
				outcome = Outcome.Unavailable;
				Log.Info("确认 SecRandom 状态失败：" + ex.GetType().Name + "：" + ex.Message);
			}
		}
		catch (Exception)
		{
		}
		finally
		{
			Volatile.Write(ref pingBusy, 0);
		}
		try
		{
			Outcome result = outcome;
			_ = Post(() => OnPingDone(result, requestGeneration));
		}
		catch (Exception)
		{
		}
	}

	private void OnPingDone(Outcome outcome, ulong requestGeneration)
	{
		// 确认期间用户可能关了开关：此时按钮始终可用，结果作废。之后又发起了抽取（或别的请求）、或探测已据管道消失
		// 改过按钮时，这个结果也已过期。
		if (button is null || outcome == Outcome.Cancelled || requestGeneration != generation || !DisableWhenOffline())
			return;
		ipcAvailable = outcome == Outcome.Success;
		SetButtonEnabled(ipcAvailable, ipcAvailable ? "SecRandom 可用，按钮已启用" : "SecRandom 的自动化 IPC 不可用，按钮已禁用");
	}

	// 只在状态变化时通知宿主，避免每 3 秒重复设置。
	private void SetButtonEnabled(bool enabled, string message)
	{
		if (button is null || enabled == buttonEnabled)
			return;
		if (!button.SetEnabled(enabled))
			return;
		buttonEnabled = enabled;
		Log.Info(message);
	}

	private static bool IsUnavailableCode(string? code) => code is CodeIpcDisabled or CodeOobeRequired;

	private static string DescribeUnavailable(string? code) => code == CodeOobeRequired
		? "SecRandom 尚未完成初始设置"
		: "SecRandom 已在设置中关闭自动化 IPC";

	// 只查管道名是否存在，不建立连接。
	// WaitNamedPipeW：有空闲实例时立即成功；实例都被占用时等满 1 毫秒后以 ERROR_SEM_TIMEOUT 失败，这也说明管道存在；
	// 管道不存在时以 ERROR_FILE_NOT_FOUND 失败。
	private static bool PipePresent()
	{
		if (WaitNamedPipeW(PipePath, 1))
			return true;
		return Marshal.GetLastPInvokeError() == ErrorSemTimeout;
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool WaitNamedPipeW(string name, uint timeout);
}
