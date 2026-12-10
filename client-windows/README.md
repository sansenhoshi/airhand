# Windows WinUI 3 客户端开发记录

安装和日常操作见 [WinUI 3 客户端使用指南](../docs/windows.zh-CN.md)。从源码生成发行包见 [Windows 安装包构建指南](Windows安装包构建指南.md)。

下文记录迁移阶段的候选构建和验证。开发前请查阅 [仓库工作指引](../AGENTS.md)、[实施交接](../docs/windows-winui3/09-implementation-handoff.md)和[候选验证记录](../docs/windows-winui3/11-client-candidate-and-regressions.md)。

## 构建与验证

需要构建 Windows x64 安装包时，请按 [Windows 安装包构建指南](Windows安装包构建指南.md) 操作。

要求 Windows x64、PowerShell 7.4+、`global.json` 对应 .NET SDK、MSVC x64/Windows SDK、可用于 D3D11/MF 的 GPU；运行 GUI 测试需要交互桌面。不需要安装 WinUI 模板或改变机器上已装的 Windows App Runtime。

从仓库根执行：

```powershell
./client-windows/build.ps1 -Core -Configuration Release -NativeTests
./client-windows/test-candidate.ps1 -Configuration Release
dotnet run --project client-windows/tests/ModelTests/ModelTests.csproj -c Release
# 使用现有 2560×1440、带 AUD 的 Annex B H.264/HEVC 测试文件；文件不能超过 64 MiB。
./client-windows/build.ps1 -Smoke -Fixture E:/path/test-1440p60.h264
./client-windows/build.ps1 -Smoke -Fixture E:/path/test-1440p60.hevc
# 真实本机屏幕采集、编码、认证会话及 WinUI 解码/呈现，不需要 Vite/WebView。
./client-windows/test-authenticated.ps1
./client-windows/tests/capture-preview.ps1 -Fixture E:/path/test-1440p60.h264
```

`build.ps1` 默认锁定 NuGet/Cargo，复用现有缓存。 `-Core` 构建独立 C ABI 库。Release 输出默认在仓库外的 `../.airhand-build/winui3/app-Release/`，包含 Windows App SDK 和 .NET 10 x64 运行时。终端资产复用 `client` 锁定的 xterm 依赖，首次构建前运行 `npm ci --prefix ./client`。

普通运行exe定位原安装配置并后台托盘启动；`--console`显式打开控制台。也可 `--console --config <原config.toml>`。同进程只选择一次安装上下文；与原托盘单实例互斥，不在新目录自动创建第二套身份。打开控制台、关闭一会话、关闭控制台与托盘退出遵守不同清理路径。

`test-candidate.ps1`使用独立loopback relay/临时配置，验证自身核心真实认证视频、输入到测试注入器、设备恢复、取消、后台重开、真实PTY/Unicode与25,000行消费ACK、多终端/桌面独立关闭。不开物理麦克风、不向OS注入测试按键，原已装服务不动。成功后生成 `verified-build.json`，包脚本校验测试过的二进制和终端资产hash后才打包：

```powershell
./client-windows/package-candidate.ps1 -VerifiedBuild ../.airhand-build/winui3/candidate-<本次时间>/verified-build.json
```

`test-authenticated.ps1` 使用现有 Cargo 缓存和锁文件，构建源码对应的本地 relay，默认只监听 `127.0.0.1:14433`，占用则拒绝启动，可用 `-Port` 更换。只启动测试进程；证书、数据库、测试身份均属临时测试环境，退出清理 relay 进程。现有 Rust 测试配置不读写用户配置，关闭测试会话不会锁屏。

## 当前接口与资源边界

- `Airhand.WinUI`：原生控制台、操控窗与终端宿主；布局用DIP，视频尺寸按CompositionScale转物理像素。
- `core/`与Rust `windows_client.rs`：同进程C ABI v3，整数句柄、调用方缓冲区、无委托回调；显式源码host策略，复用旧配置/身份/协议/服务能力，尚有Tauri编译依赖，不声称最终解耦完成。
- `native/presenter.{h,cpp}`：ABI v3；独立MF/D3D11线程、最新几何槽、stream/presented epoch、设备解绑确认/重建。输入钩子和托盘独立于解码线程。
- `create/close` 运行在后台；仅 UI 线程执行 `SetSwapChain` 和解除绑定。`SafeHandle`、窗口代际及完成信号覆盖初始化过程中关窗；UI 不等待渲染线程退出。
- 几何只有一个最新值槽；静态画面重绘保留 GPU 纹理。码流队列最多16个 AU/64 MiB（单 AU 最多16 MiB），传入数据在返回前复制；不跨 C# 传送完整解码像素。
- 调用者必须先解除 XAML 绑定、停止提交，然后关闭句柄。原型没有跨 ABI 的 native→C# 回调，不应把它误当成完整、可用于正式会话的命令/ACK 接口。
- `terminal/`和`TerminalPane`：仅终端使用本地WebView2/xterm（用户D06阶段选择）；临时InPrivate profile、受限导航/桥、消费后ACK。其他界面与音频均不借用该WebView。
- `windows_audio.rs`：Opus/WASAPI播放与显式开启的原生麦克风；无C# PCM逐帧复制。默认麦克风关闭，等待远端就绪，断开/错误后释放；硬件完整矩阵仍待验证。
- `tests/authenticated.rs` 保留上一轮命名管道纵向测试；实际候选的连接不依赖它，不改变网络协议。

## 生命周期与范围

正式LIFE01契约见[06](../docs/windows-winui3/06-terminal-and-lifecycle.md)。隐藏锚点确保异步释放和无可见窗口的托盘驻留；关闭控制台不停止host，托盘退出尝试停止服务，失败不假装成功。系统/服务停止与用户退出分开。正式注销/升级/服务失败全矩阵仍未验收。

原安装器和其他平台入口继续保留。多屏/光标/相对鼠标/手柄、完整控制中心/设置、偏好导入、音画同步、更新和安装升级仍有缺口；11列明通过/失败/未运行。不要把本地候选ZIP说成完整迁移完成或最终全原生版本。


2026-12-05：本轮UI还原与设备保存修复见 `../docs/windows-winui3/12-ui-restoration.md`。`tests/test-ui-assertions.ps1`为应用自身的固定数据断言/客户区截图入口，不启动核心、不读用户配置；整窗截图可另用`tests/test-ui.ps1`。完整设置、多显示器和全屏唤出仍未齐。


## 当前源码测试入口（2026-12-05）

2026-12-07三组补全见[15](../docs/windows-winui3/15-presence-pairing-and-pointer.md)：设备presence/加密快照、配对控制端详情/撤销、Raw Input模式/光标热点/现协议触摸已接入。C24明确不扩协议，笔属性和触摸多流限制在界面说明。356模型和原生无注入策略通过，GUI检查本轮因桌面活动未执行。`-StageOnly -StageNative -StageCore`旁路编译新输入与核心，不替换运行中客户端；视频/核心ABI3、输入ABI2。

2026-12-07 D20（依后续用户修正）：控制台与每台认证设备只记普通窗口宽高，最大化/最小化/全屏都不记；关闭重开和重连默认窗口化，重连沿用最近普通尺寸。旧Maximized字段忽略，新记录不再写入。按当前DPI换算并限制工作区，保存到当前账户ui-settings.json，不改远端分辨率或身份。315模型及前轮42导航结果、实机边界见[14](../docs/windows-winui3/14-tauri-parity-and-ux-audit.md)。

2026-12-07补全与审查：先读[14 Tauri功能对照与UI/UX](../docs/windows-winui3/14-tauri-parity-and-ux-audit.md)。现已补适应/实际大小/六级放大和原生滚动条、剪贴板文本输入、文件/文件夹公告与拖放、平台工具、防窥状态及原生InfoBar。291项模型、85项真实码流/界面、42项导航与菜单回归通过；各自候选/边界见14，不等于双机/物理输入全部通过。最新源候选由根启动脚本自动选择，安装包仍待用户确认。

先读 `../docs/windows-winui3/13-source-testing-and-completion.md`。项目根目录 `启动WinUI测试.cmd` 调用 `run-winui.ps1`；`-CheckOnly` 只查启动条件，`-BuildOnly` 只构建不打开GUI，`-NoBuild` 复用已匹配当前源码的输出。重复启动只复用相同源码/二进制的开发实例，检测到其它客户端或运行中服务会拒绝，不自动结束它们。

配置按C13放在当前账户 `%LOCALAPPDATA%/Airhand/WinUI-Dev/`，目录仅当前账户/SYSTEM可访问，原安装文件不写回。首次运行直接打开设置，在“源码测试模式”选择仅控制其他设备，或使用独立测试被控端身份；没有默认选择。用户应用前不加载核心、不生成替代身份。旧SYSTEM密钥留在导入快照；用户明确选择后使用`controller/config.toml`或`test-host/config.toml`派生文件，运行偏好存`runtime.json`。已加载后切模式只供下次手动启动，避免运行中改变身份。

设置页已接主题保存、本机锁屏/远程终端、号码管理、默认预设/自定义画质、服务器/证书与强制中转、配置路径复制；未启动时本机/网络项明确不可用。主题/默认画质存在用户目录`ui-settings.json`；语言、旧Web偏好导入和正式部署相关设置仍未完成。纯配置策略测试入口为`tests/test-source-profile.ps1`，只使用合成数据，不启动GUI/host或读取原安装配置。

中继默认值与旧Windows构建共用仓库外`.airhand-build/windows-build-settings.json`（也可显式传`-Server/-ServerFingerprint`或环境变量）。WinUI构建会把这对值传给原生核心；设置变化纳入源码/实例指纹，`-NoBuild`不能复用另一组默认值的产物。`tests/test-relay-settings.ps1`验证导入/覆盖规则；`tests/test-relay-connection.ps1`仅在已选controllerOnly、没有其它客户端/服务活动时，使用现有用户身份完成有界真实中继握手，既不启动host，也不建立远控/输入会话。2026-12-05真实连接成功证据见13的中继修复记录。

会话顶栏已补实际媒体链路、显示器数量/当前屏/选择器与原协议单屏切换，13–14pt文字和原生Tall标题栏统一居中；性能详情在窄窗收纳，具体未验收边界见13。客户端运行期间可用`run-winui.ps1 -StageOnly`旁路构建C#候选，原进程和文件不动；退出旧客户端后再次运行根启动脚本，匹配候选会被自动选用。`tests/test-session-chrome.ps1 -Executable <candidate exe>`为严格禁输入、活动中止的离屏只读检查，未跑成功不能称视觉验收通过。

2026-12-06：多显示器页签按用户进一步指定改为原生TabView静态模式，禁用新增、关闭、拖拽重排；宽窗同行，窄窗另置顶部一行，保留目标屏进度和同一视频面板。此前NavigationView Top的67项检查为历史结果，当前TabView滚动与验收状态见13；真实双机切屏仍不由合成UI夹具替代。控制台左侧NavigationView保持不变。

编码按原客户端策略处理：新草稿AV1→H.265→H.264，hello后按共同能力调整；已保存的兼容编码保留。协议标识为`h265`，`hevc`仅作为旧偏好别名读取；详情同时显示请求值、双方能力和远端实际编码，三者不混同。当前保存为h264的设备可在更新后明确选择H.265。`tests/test-codec-capabilities.ps1`为无GUI/网络/输入的真实本机MF/D3D11解码探测；结果与协商/UI回归见13。

控制台左侧现统一使用NavigationView Left：远程连接、我的设备导航项和组件内置设置入口。独立“本机”项移除，本机信息保留在远程连接页。`tests/test-console-navigation.ps1 -Executable <candidate exe>`执行受保护的只读离屏导航检查；当前38项通过，包含设备详情不自动连接、草稿/选中保持、删除回退、原生设置选中与响应式布局，证据见13。

连接详情现含最近一次切屏分段耗时和关键帧丢弃计数，用于区分远端/通知、UI确认、关键帧和Present观察阶段。源码模式另将固定结构计时写入`%LOCALAPPDATA%\Airhand\WinUI-Dev\diagnostics\display-switch-*.jsonl`，不含身份、控制码、地址、码流或画面；`watch-display-switch.ps1`可只读跟随。主动切屏通知先应用再继续投递视频，呈现代际独立递增，恢复检查临时16ms。`tests/test-switch-latency.ps1 -Presenter <dll>`只测本地文件码流重置到Present，无窗口、网络或输入；本地15–31ms结果不能代替真实双机切屏总耗时或性能改善幅度。

2026-12-07 D17：切屏创建独立SwapChainPanel/呈现器，保留旧画面直到新首帧及布局就绪，再单独回收旧容器。每视图最多一个显示容器加一个候选，取消/关闭会回收两者；不重复连接同一远端。Windows被控端停止旧管线发布后可启动新管线，旧线程异步回收，退出时仍全部等待。该端需实际更新核心才能生效，源码脚本不替换远端或安装程序。

`run-winui.ps1 -StageOnly -StageCore`可在独立候选目录编译更新后的核心，保留当前客户端；主启动脚本在用户手动退出旧实例后选择匹配候选。`tests/test-video-handoff.ps1 -Presenter <dll>`验证两份真实MF/D3D11文件码流容器独立；`tests/test-pipeline-output.ps1`验证Windows输出屏障；`tests/test-video-handoff-ui.ps1 -Executable <exe> -Fixture <AUD码流>`为受保护的无核心/网络/输入离屏界面夹具。当前实际通过范围及暂停项见13。

2026-12-07 D18/C23：用户选择“后台低清预热”。双屏且对端支持至少两路时，沿用同一会话固定两路，后台请求短边540px，点击已就绪画面只做本地面板/输入流切换，再恢复当前画质。首次预热可能需要等待，高清恢复可能另有等待/暂时停帧；不把缓存提升当作高清瞬时恢复。低清预热为固定策略，不提供切换选项；旧偏好不再生效。非双屏、单路能力或映射收缩均回退；Frame/ACK/关键帧/鼠标坐标不再只处理stream 0。日志区分warm-stream-ready、复用帧的first-present-observed和quality-keyframe-queued。71项核心/网络/输入关闭的实际离屏界面与码流断言已通过，并查看了标题栏截图；双机现场时延仍需用户操作后采集。

2026-12-07 D19：顶栏连接码/链路徽章移除，详情完整保留；设备名限制约3em并省略。统计按钮宽窗252DIP、窄窗36DIP，等宽数字和省略号限制内容，数字增长不再挤占页签。后续按用户要求取消TabView额外强化轮廓、边框及间隔，恢复原生默认外观/键盘/滚动。`test-session-chrome.ps1`此前127项只读离屏断言覆盖一至五位FPS、极端码率/RTT、4种窗口宽度、8屏滚动和自有窗口标题栏命中；取消强化后构建通过，但本次GUI请求因桌面使用中暂停，详见14。

本轮安全运行器默认无真实输入授权。历史 `test-candidate.ps1`、`test-authenticated.ps1` 和无防护窗口截图脚本已阻止直接启动，保留作历史实现参考。使用有共享互斥、用户活动/前台变化中止、nonce/路径/PID核验的 `tests/test-ui-assertions.ps1`，只在桌面空闲且没有现有WinUI客户端时运行一次指定只读夹具。完整键鼠注入必须另行明确目标、序列、时长；不要用旧命令绕过防护。
