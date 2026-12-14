# SecRandom 闪抽插件

<img src="icon.png" width="96" align="right" alt="SecRandom 图标" />

[Inkeys](https://github.com/Alan-CRL/Inkeys) 的第三方插件：在主栏上添加一个“闪抽”按钮，点击后通过 [SecRandom](https://github.com/SECTL/SecRandom) 的自动化 IPC 让它执行一次快速抽取，由 SecRandom 显示抽取结果。

抽取功能由 SecRandom 提供，通过 [SecRandom 集成 SDK](https://github.com/SECTL/SecRandom-Integration-SDK) 联动。

- 插件 ID：`sectl.secrandom`
- 作者：AlanCRL、黎泽懿_Aionflux
- 许可证：GPL-3.0-only（见 [LICENSE](LICENSE) 与下文“许可证”）
- 仓库：https://github.com/InkeysPlugin/InkeysPlugin-SecRandom

## 使用前提

- 桌面版 SecRandom 3.2.0 或更高版本，已完成初始设置，并在 SecRandom 的设置里开启自动化 IPC。SecRandom 与 Inkeys 在同一台电脑、同一用户下运行。
- Windows 10 或更高版本，并安装了与 Inkeys 架构相同的 [.NET 10 运行时](https://dotnet.microsoft.com/download/dotnet/10.0)（这是 C# 插件，Windows 7、8、8.1 上不可用）。
- Inkeys 支持 C# 插件与插件 SDK 0.2.0（插件页能看到并启用本插件）。

## 安装与启用

Inkeys 自带一份本插件的安装版（内置第三方插件）：在设置的“插件”页找到 SecRandom 闪抽，点“安装”即可，安装后的启用、卸载、升级与降级都在它的详情页里。也可以手动安装：

1. 把整个插件目录 `sectl.secrandom\` 放进 Inkeys 程序目录下的 `Inkeys\Plugin\`。
2. 在 Inkeys 设置的“插件”页的“内置插件”块里启用本插件，重启 Inkeys。本插件是内置第三方插件，不受“第三方插件”总开关影响。
3. 在设置的组件页把“SecRandom 闪抽”加入主栏。

## 设置项

在插件详情页里：

| 设置项 | 说明 | 默认 |
| --- | --- | --- |
| SecRandom 未运行时禁用按钮 | 开启后每 3 秒检测一次 SecRandom 的管道是否存在（只检测、不连接）；SecRandom 启动时以及之后每分钟确认一次自动化 IPC 已开启。检测不到或 IPC 未开启时按钮变灰。关闭后按钮始终可点，失败只在日志里留一条警告 | 开 |

## 工作方式

- 点击后在后台调用 `draw.quick.trigger`，最多等 5 秒，不会卡住 Inkeys 的主栏。快速抽取按 SecRandom 自己的设置执行。
- 同一时间只有一个请求；上一个还没结束时再点会被忽略。请求失败不会自动重试（抽取可能已经执行）。
- 失败（SecRandom 没运行、关闭了自动化 IPC、超时等）只在 Inkeys 日志里写一条警告，不弹窗；SecRandom 不可用时按钮随即变灰。
- 每 3 秒的检测只看管道在不在，不向 SecRandom 发请求；只有确认 IPC 是否开启时才发一次 `system.ping`（每分钟最多一次）。
- Inkeys 退出时取消进行中的请求。

## 从源码生成

需要 .NET SDK 10 或更高版本，以及 Inkeys 插件 SDK。SDK 仓库暂未公开，公开后这里会给出地址。

1. 把 SDK 仓库与本仓库并排放在同一目录下（`..\SDK\`），在 SDK 仓库的 `dotnet\` 目录打包 C# 运行时库：

   ```
   dotnet pack src\Inkeys.Plugin -c Release
   ```

   本仓库的 `nuget.config` 从 `..\SDK\dotnet\artifacts\packages` 取 `Inkeys.Plugin`；`SecRandom.Integration.Client` 从 nuget.org 取。
2. 在本仓库目录生成：

   ```
   dotnet build -c Release
   ```

   生成之后的插件目录在 `out\Release\sectl.secrandom\`。
3. 调试：设置环境变量 `INKEYS_DEBUG_EXE` 指向 `Inkeys.exe`（或在工程旁的 `Inkeys.Plugin.user.props` 里设置 `InkeysDebugExe`），然后 `dotnet run --launch-profile Inkeys`，或在 Visual Studio 里按 F5。Inkeys 会以 `--plugin-dev-dir` 直接加载生成的插件目录（需要先在“插件”页打开“第三方插件”总开关）。

## 许可证

本插件以 GNU General Public License v3.0 only（GPL-3.0-only）发布，全文见 [LICENSE](LICENSE)。

本插件依赖并随插件目录分发 `SecRandom.Integration.Client` 与 `SecRandom.Integration.Abstractions`（SECTL，GPL-3.0-only），因此整体只能以 GPL-3.0-only 分发。插件图标 `icon.png` 取自 [SecRandom](https://github.com/SECTL/SecRandom) 仓库的 `resources/secrandom-icon-paper.png`（GPL-3.0）。Inkeys 插件 SDK 的 C# 运行时库 `Inkeys.Plugin` 为 MIT 许可。
