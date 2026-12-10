# 09 Windows WinUI 3 实施与新会话交接

2026-12-10 CON07 快照回归修复。设备详情重建时直接使用本次创建的布局元素挂载已解码快照，并按页面代际丢弃过期绘制结果。Release 和 504 项模型断言通过，升级包归档与 SHA-256 已校验。双设备切换的离屏用例因桌面活动保护尚未运行。

2026-12-10 六期（C14、UPD01）已实施。Windows Release 自包含发布 .NET 10 x64，NSIS 保留 WebView2 首装检测。设置页通过按钮手动查询 GitHub Releases，构建时可覆盖更新仓库。Release 构建、原生输入模型、504 项 C# 模型断言、安装包服务入口自检、归档及 SHA-256 检查通过。干净系统安装、覆盖升级与界面点击待验证。规范检查仍报告既有旧源码基线漂移。构建入口见[安装包构建指南](../../client-windows/Windows安装包构建指南.md)。

二期协议扩展专项（`#010`/`#022-二`/`#018-二`/`#002-二`）收尾更新：`#010` 已实现 `ControllerMsg::PointerInput`（可靠围栏，携带前一段指针区间的最终位置与有序边沿事件）+ `ControllerDatagram::Pointer`（不可靠移动，epoch/seq/累积位移，被控端仅消费新序号并等待围栏先行），`POINTER_DATAGRAM` 能力位经 `ControllerIntro`/`HostVerdict` 协商，旧端自动回退原 `Input` 流；`#022-二` 已实现截图 `ClipImage` 元数据 `ImageOffer` 公告 + Win32 延迟渲染 DataObject（`<1ms` 挂占位，PNG/`image/png`/`CF_DIB`/`CF_DIBV5` 按需渲染，SHA-256 校验），图像本体走 `Via::Direct` 优先、每张图独立单向流、`DIRECT_WINDOW` 16 MiB 信用窗口，`CLIPBOARD_IMAGE_PULL` 能力位协商，旧端回退整包 `ClipboardImage`；`#018-二` 已实现 `DIRECT_PLAINTEXT_MEDIA` 能力位：`Via::Direct` 视频/文件流免除内层重复 AEAD（保留跨路合并的单调帧计数），直连写失败回退中转时按同一计数即时补 `seal`，中转路径保持双层加密；`#002-二` 已实现独立原生子 `HWND` 视口（`avw_hwnd` ABI：0 合成待定/1 撕裂就绪/2 不可用，`CreateSwapChainForHwnd` + `DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING` + `Present(0, DXGI_PRESENT_ALLOW_TEARING)`，仅无边框全屏/游戏模式启用，笔/触屏与浮层可见时自动隐藏并回退 `SwapChainPanel` 合成路径，设备丢失自动降级重试）。修复了 `clipboard.rs` 中 `changed()` 误插入 Linux 专属 `x11_watch` 模块（导致 Linux 构建失败）的中断遗留缺陷。验证：Rust 主工作区 `cargo check --workspace --all-targets` 通过，全量测试 link 188 / proto 45+8 / server 63 通过（含 5% 丢包 40ms RTT 指针围栏集成测试、直连明文计数器与中转补 `seal` 测试、延迟渲染不预取与 DIBV5 渲染测试）；`client/src-tauri`（含 `winui-host`、`windows-image-pull`、`clipboard-diagnostics`）编译与库测试通过；`android/native` 按 0.4.5 锁文件编译通过；v0.4.4 ↔ 新协议层交叉兼容 harness（`compat-old`/`compat-new`）通过；WinUI `-Public` Release 构建（无中转配置、`-Core`、`-InputModelsOnly`）与原生输入模型测试通过，`--verify-service-cli`/`--verify-diagnostics` exit 0，载荷与安装包隐私字节扫描 0 命中；升级安装包 `releases/Airhand_0.4.5_phase2_upgrade_windows-x64-setup.exe`（`50,546,485` 字节，SHA256=`029D9B12D81608C2E16AC81D1DA1AB2338C747953420CA2F8E946D54FCAF2794`，NSIS `RequestExecutionLevel admin` 清单；本次未执行运行时 `RunAsInvoker` 740 门验证，执行安装器被权限策略拦截，0.4.4 同构门曾通过）。仍待实机验收：5% 丢包 + 80ms RTT 真实轨迹与落点、PresentMon `Hardware: Independent Flip` 命中、完整新旧客户端互连矩阵。

最近实施更新：2026-12-08，Asia/Shanghai。D26（C14）已按用户要求同步更新设置页与随包说明中的最新快捷键/交互文案、修复 `-o` 输出路径尾斜杠副产物、接入 WinUI 预 XAML 系统服务命令行（`awc_service_cli`：`--service`/`--agent`/`--install`/`--stop`/`--uninstall`/`--install-vdd`/`--uninstall-vdd`/`--terminal`）与服务模式剪贴板文件桥/升级退出事件、已安装托盘平滑唤醒与 `airhand://` 邀请链接接力，并编译通过**强制要求管理员权限**的 Windows NSIS 安装包 `releases/Airhand_0.4.4_winui_20261208-170205_windows-x64-setup.exe`（`50,058,827` 字节，SHA256=`14C8B28C4F964A0E1C76C9CFF7845425F9BC7A71FB203EE21A943C3045275520`，PE 清单 `requireAdministrator` + 运行时 `RunAsInvoker` 防绕过双拦截校验 exit `740` 通过）及更新版绿色候选包 `releases/Airhand-WinUI-Candidate-20261208-170245-x64.zip`（SHA256=`F6740C7F73F542136F568AB918ACBDFB88FAEFC103084120DE6608BCF1BE3C8A`，基于 `stage-20261208-090023-500Z/app-Release`；C# 模型 482 项、Rust 核心 158 项、`--verify-service-cli`、`--verify-diagnostics`、嵌入终端双主题测试及双容器 1440p60 H.264/HEVC 交接均通过）。此前同日：被控端 UIPI 输入注入防卡键与管理员单实例防静默退出修复已落地（`windows.rs` 按实际 `SendInput` 注入计数跟踪系统已按下与待释放键鼠状态并在 100ms 后台重试释放、节流记录 UIPI 拦截日志，`service.rs` 为 `SYSTEM` 会话代理令牌补充 `TokenUIAccess`，`SingleInstancePolicy`/`DevelopmentInstance`/`App.xaml.cs`/`run-winui.ps1` 拒绝在管理员启动遇到非管理员后台托盘实例时静默退出或误复用旧进程）；D25（CON01/CON02/CON06/CON07）移除左侧“已打开的连接”分组、在左侧“我的设备”增加本机“操控中”状态与右键菜单“断开连接”（带设备名询问确认）、在右侧设备详情页直接提示“本机正在控制此设备”并提供断开确认按钮，以及在本机被桌面远控期间整体禁止向外发起远程桌面与远程终端连接（核心与界面双重拦截）已落地；D24（SES01）远控窗口标准 32 DIP 标题栏（`TitleBarHeightOption.Standard`）、移除重复详情按钮并按宽度渐进展示帧率/带宽/延迟（保底保留延迟）及右侧指标悬浮六项关键信息已落地；D23（CON06/CON08/SET01）移除设置页底部三个冗余生命周期按钮、取消侧栏“我的设备”列表项左缩进并为其挂载原生右键菜单（重命名/置顶/移除）；D22（C03/IN01/IN03）桌面无抢占悬停接管（滑入即控、滑出即放）、多操控窗原子交接及游戏模式精确画面区`ClipCursor`锁定/吞激活点击已落地（input ABI 5）；新一轮Tauri等价功能与UI/UX对照见[14](14-tauri-parity-and-ux-audit.md)，先读该表再继续，避免重做已有阶段。

最新三组缺口接入见[15](15-presence-pairing-and-pointer.md)：presence/按需快照、配对控制端详情/撤销、Raw Input/光标/现协议触摸已进入主流程，356模型及原生策略通过；GUI请求因桌面使用中未执行。C24用户明确保留现协议及触摸/笔限制，input ABI2，视频/核心ABI3。当前候选以15为准。

后续用户修正已落实：TabView取消额外强化轮廓；D20控制台/每台设备只记普通宽高、不记最大化/最小化/全屏，重连默认窗口化。当前315项模型及历史42项导航结果、实机边界和最新候选见14。

日期：2026-12-05，Asia/Shanghai。实际仓库：`E:\MyProject\RemoteDesktop\airhand`；其父目录是本机工作区，不是本仓库Git根目录。相对路径均从实际仓库起算。

本文交给新会话的agent作为实施入口。先主动查已有规格、冲突与源码，再开始实现；不需要用户重新描述每个界面。当前已有可运行Release候选，但并非迁移完成；先读[13源码测试与当前收敛](13-source-testing-and-completion.md)、[12本轮UI还原](12-ui-restoration.md)及[11先前候选验证](11-client-candidate-and-regressions.md)，[10](10-m0-m1-validation.md)保留首轮证据。

## 1. 当前交付与事实边界

- 已有01–08共八章详细规格、README、源码基线与校验脚本；本文件新增实施顺序和交接指引。
- 记录了66项界面/交互条目、22项冲突、38个验收场景；中英文各523个词条的定位与138个源文件摘要见[baseline.json](baseline.json)。这些是编写时的数量，不是新会话可不检查的永恒事实。
- **已建立独立WinUI实验工程并取得真实本机认证视频、文件码流和截图证据；完整M1仍未完成。** 正式输入、DPI/坐标全矩阵、托盘/服务生命周期与性能对照尚缺；不能把原型或现有测试定义当成整个功能完成。
- 源码基线来自提交`122f1709c7cf418d71638e43b6fd1c34e6111b6d`及当时工作区；后续会有变化，新会话以实时检查为准。
- 编写交接时已有五个未提交的包/版本相关文件修改：`client/package.json`、`client/package-lock.json`、`client/src-tauri/Cargo.toml`、`client/src-tauri/Cargo.lock`、`client/src-tauri/tauri.conf.json`。它们不是本次文档工作的产物，不得回滚或覆盖。文档目录及AGENTS也可能尚未提交，切分支/工作区前要保护。

## 2. 已确认决策：实施中直接遵守

| 决策/约束 | 执行要求 | 不能误读成 |
|---|---|---|
| Windows UI采用WinUI 3，可用C# | 独立Windows界面工程，复用合适原生核心 | 所有核心逻辑重写C# |
| 其他端保留现有架构 | 旧Tauri/移动端/Web路径继续可用 | 删除公共React/Tauri源码 |
| D04视频核心已定 | 先沿用Media Foundation解码＋D3D11呈现 | 改用MediaPlayerElement接管当前视频 |
| 生命周期变化尽量小 | 保留LIFE01所有用户可见语义 | 套模板“最后一窗关掉就退出” |
| 性能优先、交互可改善 | 改善缩放/焦点/菜单/窗口衔接，实测证明 | 所有像素和旧定时器机械复制 |
| 可以采用替代交互 | 先列差异、按影响逐项选择 | 可任意删终端、手柄、文件功能 |
| 规格轮与实施轮分开 | 用户已在2026-12-04授权从M0/M1实施，常规实现验证自主推进（D05） | 已授权发布切换、改变部署或全量替换 |

**注意：D04固定的是解码与呈现核心，不是旧ForHwnd宿主、消息队列和线程绑定。** WinUI接入所需的宿主/交换链绑定、尺寸传递、覆盖层、焦点和调度适配仍可做；具体方案需验证，不能把“复用核心”实现成无条件保留原延迟。

## 3. Agent自主查阅协议

### 3.1 首轮先读四处

1. 仓库[AGENTS.md](../../AGENTS.md)和本文。
2. [README](README.md)确认完整目录及证据用词。
3. [07冲突和决策](07-conflicts-and-decisions.md)：读已确定边界、C01/C22、C04、C03/C18、C14和决策表；其余按当前任务查阅。
4. [06生命周期](06-terminal-and-lifecycle.md)的LIFE01–LIFE03及[08验收](08-acceptance-and-migration.md)的迁移顺序。

不要一开始把全部源码、node_modules和旧构建日志倾倒到上下文。`baseline.json`先做索引查找；源码摘要不是要求每次阅读7000行JSON。

### 3.2 实现前按任务定位

| 当前任务 | 必读规格 | 必查源码 |
|---|---|---|
| 主题、字号、间距、控件和断点 | [01视觉](01-visual-system.md) | main.tsx、ui.css、styles.css、components/ui.tsx |
| 控制台、设备、连接、邀请、配对 | [02控制台](02-console-and-devices.md) | ConnectView、actions、store、devices、connection-share |
| 设置、服务器、更新、确认 | [03设置](03-settings-and-server.md) | AppMenu、CustomQuality、ConfirmDialog、server-config |
| 操控窗口与控制中心 | [04操控界面](04-session-and-control-center.md) | SessionView、QualityPanel、PopoutView、session |
| 视频、输入、声音、文件、手柄 | [05行为](05-input-media-and-files.md) | native/viewer.cpp、native/mod.rs、input、audio/mic、files/gamepad |
| 终端、窗口退出、托盘、服务安装 | [06终端与生命周期](06-terminal-and-lifecycle.md) | TerminalView、terminal、lib.rs、tray、winsvc、windows/hooks.nsh |
| 替代交互、框架限制 | [07冲突](07-conflicts-and-decisions.md) | 所涉及C编号的源码；对应SDK官方资料 |
| 宣称某阶段完成 | [08验收](08-acceptance-and-migration.md) | 对应A编号、真实运行记录、截图和性能原始数据 |

建议在仓库根目录使用有范围的搜索：

```powershell
git status --short
rg -n 'C04|D04|LIFE01' docs/windows-winui3
rg -n '目标功能名|对应词条key' client/src client/src-tauri/src -g '!**/target/**'
node docs/windows-winui3/scripts/check-spec.mjs
```

若工作区根目录是`E:\MyProject\RemoteDesktop`，先进入`airhand`；初次广搜排除`.airhand-build`、target、node_modules、dist、releases。已有构建副本和日志不是当前源码权威。

### 3.3 有疑问时的处理顺序

当前用户指令 → 已确认D编号/生命周期约束 → 对应规格 → 当前源码及测试 → 与实际SDK版本一致的官方文档/样例 → 有针对性的原型。文档与源码冲突时记录差异；用户意图不因旧代码缺陷而失效。

框架能力随版本变化，agent须自行确认本机.NET、Windows SDK、Windows App SDK、编译器和可用模板；涉及SwapChainPanel、COM、DispatcherQueue、AppWindow、ContentDialog、发布运行时等，优先查Microsoft官方资料。不要引用“最新版本”而未核实，不盲目执行整仓依赖升级。

已授权、可逆且不改变用户语义的实现步骤自主推进。真正改变功能、生命周期、安装/身份兼容，或要阶段保留WebView时，按C编号提出**当前最关键的一项**选择，并先把独立可验证工作做完；不能一次要求用户决定22项，也不能每做一页都重复确认。

## 4. 第一轮实施的具体任务

默认从**M0环境/基线与M1真实视频窗口验证**开始。新会话若有更明确范围，按新指令执行。不要先重写全部页面，也不要先大规模移动Rust目录。

### M0：现场检查与可复现构建基础

输入：现有仓库、D01/D04、LIFE01、C01/C04/C14。

工作：

1. 检查Git状态、当前分支和工作区内新增文件，确认本机工具链、GPU/交互桌面可用性；检查现有build-windows.ps1、构建缓存和环境设置，避免无意全量重建。
2. 运行规格检查并分类错误。若是源码摘要漂移，定位哪些文件已变、是否影响本阶段，记录实际差异；**不能执行snapshot --write只为消除红字**。
3. 验证必要的现有构建/测试命令与依赖可用性，区分缺少工具、代码失败和需要交互桌面。不要把“未运行”写成通过。
4. 建立最小独立Windows工程和可复现构建入口；目录可用`client-windows/`，命名是建议，先遵守现有实际目录约定。保持旧Windows/Tauri入口可运行。
5. 记录本原型的.NET、WinAppSDK、Windows SDK和架构版本；只将所需Windows依赖放入独立构建边界，不让服务端根workspace或其他端构建强制依赖WinUI。

输出：可构建的原生UI入口、工具链/命令记录、相关冲突的验证计划。只显示空壳不是M1完成，也不要将M0阶段模板标记成“客户端迁移完成”。

### M1：Media Foundation＋D3D11接入WinUI的纵向验证

保持D04，重点验证C04/C19/C20，并及早覆盖C01/C03。首选验证SwapChainPanel宿主是当前建议，尚非用户确认的最终宿主选择；可做不替换正式入口的实验。

最小链路：

```text
既有真实认证会话/码流
  → 现有Media Foundation解码
  → 现有D3D11视频处理与颜色路径
  → 新界面宿主适配
  → WinUI窗口中的真实视频
```

工作和底线：

- 先读现av_open_embedded/av_push/av_embed、Viewer运行循环、Graphics::resize/present和Rust registry/placements。梳理谁拥有窗口/设备/解码器/交换链，避免只重建外壳却新连一次远端。
- 将宿主操作与媒体核心拆出清楚边界。现CreateSwapChainForHwnd不是SwapChainPanel的即插即用对象；按官方示例核实交换链类型、COM绑定、线程和释放约束。
- UI仅提交最新窗口几何/状态。连续Resize合并旧请求，渲染线程先缩放已有纹理；静态远端无新帧也应铺开。远端400ms尺寸请求防抖与本地缩放分开。
- 不在C#逐帧复制完整像素，不以CPU截图/Bitmap刷新视频。测试图可用于隔离渲染问题，随后必须接真实解码/真实会话，不能冒充端到端验证。
- UI线程不等待MFT、GPU同步、网络/文件或阻塞的跨线程窗口消息。任何异步回调带会话/窗口代际与取消，关闭后不得触碰已释放对象。
- 本地菜单或输入框拿到焦点时不向远端发键；失活/关闭/切屏时释放按键、鼠标键和约束；长按Esc逃生保留。
- 验证两个独立窗及关闭其中一个，记录剩余会话/服务状态。不要用两个测试窗掩盖重复建了两个同设备会话。

退出条件：真实视频、尺寸响应、颜色/坐标、菜单覆盖、焦点释放、窗口资源回收有可核验证据；对应A15–A22、A35的适用子集写明实际通过/失败/未运行。失败则记录宿主方案的具体限制，继续可独立推进的接口/生命周期验证；不能偷偷改用另一个视频引擎。

### M2：核心和宿主接口收敛

基于M1确证的问题渐进抽接口，不先把整个src-tauri当成可直接P/Invoke的DLL。现工程crate-type是rlib、核心大量使用Tauri AppHandle/Manager/Emitter，必须以当前源码复核。

建议区分：UI进程与窗口管理、会话/设备/信任服务、视频呈现接口、音频/麦克风/手柄适配、系统服务/剪贴板/文件提供器。ABI明确版本、句柄、错误、字符串/缓冲区释放、回调线程和取消订阅。句柄可用安全所有权封装，禁止把Rust内部对象地址当稳定的跨语言公共契约。

同进程原生库或后台宿主进程是待验证的实施方式；若方案改变进程拓扑，必须说明对LIFE01、升级和会话所有权的影响。不要将普通UI提升为管理员来解决服务或拖放问题。

## 5. 后续阶段与依赖

| 阶段 | 内容 | 实施前查阅/验收 |
|---|---|---|
| M3 | 控制台、连接、设备、本机、设置、服务器、更新、确认框 | CON/SET/SRV/UPD/DLG；A02–A14；66条目按页更新状态 |
| M4 | 操控顶栏、控制中心、显示器、全屏、缩放、输入 | SES/CC/IN；A14–A23，先正确性再动效 |
| M5 | 声音、麦克风、剪贴板、文件、手柄、本地增强 | AV/IO/PAD；C10/C11/C12/C15；A24–A30 |
| M6 | 原生终端与原终端行为还原 | TERM；C09；A31–A34；先验证控件，不用普通文本框模拟 |
| M7 | 托盘/服务/安装升级、整体验证、Windows发布切换 | LIFE/SHELL；C01/C02/C13/C14/C22；A01/A35–A38 |

生命周期、身份、安装兼容和终端候选调查必须前置，表格不是允许到M7才发现核心阻塞。可以并行推进彼此独立的模块，但本文件不要求创建子agent、多个会话、额外工作区或PR；这些按用户/环境明确授权与需要决定。

## 6. 必须标注并反复检查的注意点

### [P0] 生命周期保持

- 关闭一台操控窗口，只断该会话；关闭显示器附属窗口，归还其视图；关闭控制台按活跃会话确认后结束其控制端会话，被控端继续。
- 托盘退出与关闭控制台不同。系统服务模式当前退出会尝试停服务，失败不能谎报停止；系统注销、升级、崩溃恢复也不能共用无差别清理。
- 无可见窗口时仍能按既有方式从托盘打开；不能仅相信WinUI模板默认行为。LIFE01是权威矩阵。

### [P0] 复用视频不等于零适配

- Media Foundation＋D3D11已确定，SwapChainPanel/原生子窗/Composition宿主未最终确定。
- 保持NV12/BT.709与RGB色彩范围、光标热点、黑边、裁剪与输入坐标正确；分辨率切换/设备丢失恢复需明确资源所有权。
- 不能用更多缓存掩盖卡顿，不能逐条消费过时Resize，不能只等新编码帧再放大。

### [P0] 浏览器依赖不能遗漏

- 音频/麦克风和本地增强有Web实现，不能全部归入“Rust核心已复用”。
- xterm.js最终原生替代仍需验证；用户已通过D06明确允许仅终端阶段保留WebView2/xterm，其他界面继续WinUI。
- Gamepad发现/震动、剪贴板/虚拟文件和文件选择器需各自适配，不能只画出可点击开关。

### [P0] 数据、发布与其他端

- 保留控制端身份、配对信任、DPAPI账户上下文、config.toml兼容；不因新语言/新程序路径生成另一套身份。
- localStorage偏好先核验可读性，再做一次性导入；隐私WebView数据不能承诺一定可恢复。
- WinUI不预先决定MSIX。现NSIS、当前用户/全用户模式、服务、驱动、更新器/文件名都需适配验证；具体发布方式在C14逐项选择。
- 不删除其他端仍需要的Tauri/React代码，不把Windows SDK依赖加入跨平台必经路径。

### [P1] 源码、样式和可达性

- 以实际Windows independentSessions路由为准，不能照旧usage文档恢复成桌面标签栏。
- ui.css最终覆盖规则比styles.css旧注释更接近现状；实色卡片、40逻辑像素顶栏等按01说明。
- 手柄入口、工具栏收起、本地增强、桌面拖入、Ctrl+Alt+Shift+M存在待核验/适配点，按C15登记，不因找到词条/函数就宣布可用。
- 普通视频覆盖和对视频做实时毛玻璃不是同一能力；透明/背景采样限制按官方文档与实际SDK验证。

### [P1] 性能声明和实测

- “WinUI更丝滑”是目标，不是已获得的数据。窗口响应、帧间隔、输入释放、CPU/GPU/显存/私有内存、冷启动/托盘重开分别测。
- 同机同码流同DPI对比旧新；记录t0窗口变化到t4新尺寸Present，区分Web/IPC等待、资源重建与呈现等待。
- 文档检查/编译通过不等于真实视频/GUI/服务升级通过；模拟画面不等于真实会话。

## 7. 测试、证据和不完整环境的处理

已有入口：

```powershell
node docs/windows-winui3/scripts/check-spec.mjs
# 后续按实际改动选择：client的npm测试、src-tauri的cargo测试、现Windows验证脚本、WinUI工程构建和对应GUI测试。
# 具体参数先读现脚本；不要为文档或小范围改动盲目重跑所有平台/全部硬件测试。
```

原型的临时日志、性能原始数据和脱敏截图可放Git已忽略的`.airhand-build/winui3/`，已有构建缓存路径按本机实际设置复用。仓库内保留可复现脚本和简洁结果摘要，不提交密钥、真实控制码、设备记录、用户证书、巨大构建产物。

没有交互桌面或真实远端时：完成可做的构建、接口/取消/所有权测试和可运行验证工具，清楚列出缺失条件与复现命令。不能把条件不足改写为“全部通过”，也不能因一项GUI验证暂不可做而停止所有独立代码工作。

每个阶段最少留下：相关规格ID/C编号/A编号、实际修改文件、构建和测试命令/退出码、环境版本、截图/日志位置、未验证项、剩余冲突与下一步。发现文档缺漏先据源码补事实；涉及体验变化再登记选择。

## 8. 决策与进度更新规则

将用户新确认写入07的D表，注明日期、选择、影响范围和实现证据，并同步相关章节；不要只记在agent聊天记忆里。无须为本文件列出的既定边界再次索要批准。

源码基线保持历史证据：有意改变源文件后，原hash漂移是信息，不允许为“绿灯”悄悄重生成旧基线。若确需新的阶段基线，保留旧版和变更说明，并明确新旧验证含义；只新增文档条目时可定点维护文档注册列表，不重采源文件hash。

当前进度表：

| 阶段 | 当前状态 | 已有证据 | 下一步 |
|---|---|---|---|
| 规格与交接 | 原始规格与交接完成；实施证据已另记10，旧版实机基线待采集 | 历史源摘要；新增原型GUI截图/验证，不含性能对照 | 依据10继续，保持历史基线 |
| M0 | 独立工程/锁定构建与工具链已落实；旧版截图/性能基线未补齐 | .NET10/WinUI/MSVC编译、原生/现有回归；详见10 | 补旧/新同机基线，保持独立构建边界 |
| M1 | 输入/真实连接/设备恢复已接入。2026-12-10 修复自动鼠标在游戏捕获与桌面定位之间的转换 | 自带核心真实视频、输入到隔离注入器、设备恢复、取消与代际，见11。自动鼠标回归见D22 | 补双机游戏视角、实体输入、DPI/多屏、长期性能 |
| M2 | 同进程C ABI/配置身份服务门面已接；仍有旧Tauri编译依赖 | core整数句柄/缓冲区；原数据复用，见11 | 渐进拆分和完整异步/服务边界 |
| M3–M5 | D17/D18/D19保持；补本地显示/滚动、剪贴板/文件、工具、防窥、原生状态；全量未齐 | 14记录291模型、85码流/界面、42导航、浅深窄菜单及127项顶栏检查。2026-12-10 简化 D24 悬浮性能行，Release 构建和 510 项模型断言通过，离屏界面检查因桌面活动暂停 | 按14差异矩阵补设备/输入/同步等；C23双机性能、完整DPI/物理输入/关闭矩阵仍缺 |
| M6 | 用户已选D06阶段终端WebView2/xterm；真PTY/Unicode/流控/多终端子集通过 | 25,000行约1.75MB消费ACK、同设备两终端加桌面独立关闭 | IME/选择/剪贴板/恢复全GUI矩阵；后续原生替换 |
| M7 | 正式发布切换未开始 | 旧安装器/服务/驱动路径保留 | C14及完整升级/注销/失败验收 |

后续agent按实际结果更新本表；不要将读完文档或创建模板视为阶段全部完成。

2026-12-10，M3–M5 的 SES03 重连遮罩和 CC03 画质菜单分组已实现，界面规格见[会话与控制中心](04-session-and-control-center.md)。Release 构建、510 项模型断言和 6 项相关离屏断言通过。完整顶栏离屏用例在其他断言处失败或因桌面活动中止，双机重连画面尚未实测。规格脚本报告旧客户端源码与历史基线存在差异。

2026-12-10，控制台连接卡、本机卡、设备详情和设置卡接入 [V03 彩色标题图标样式](01-visual-system.md#v03-字体图标与数字)。Release 构建通过，已确认闪电资源进入应用输出。导航离屏用例因桌面活动未启动，浅色与深色的实际渲染仍待验证。

2026-12-10，修复 WinUI 0.4.5 安装包的控制台启动崩溃。旧发布输出漏掉 `App.xbf` 和 `Airhand.WinUI.pri`，覆盖安装后新版程序读取旧资源，初始化时找不到 `ConsoleSectionIconStyle`。发布目标现包含这两个文件，安装包生成前检查文件并运行后台控制台启动验证。用旧资源在隔离目录复现异常，从新安装包解出的程序通过控制台和设置页初始化及服务入口自检。

2026-12-04实施后：`client-windows/`是可运行实验，旧客户端入口仍保留。首轮规格检查当时因 `native/viewer.cpp` 和 `tests/native-color.cpp` 报告两条有意源漂移；后续8条及本轮结果见11/12，未重采历史hash。完整命令、日志、实机截图、失败复核与下一步见10，不要重新把本阶段当成尚无工程或只有空壳。

## 9. 可直接粘贴给新会话的任务

```text
请在 E:\MyProject\RemoteDesktop\airhand 继续 Windows 客户端 WinUI 3 迁移。
先读取仓库 AGENTS.md、docs/windows-winui3/09-implementation-handoff.md 和 README，再自主按页面/能力查阅01–08规格、07冲突决策及对应源码/测试，不要让我重新逐页说明。
视频已确定先沿用现有 Media Foundation 解码＋D3D11 呈现（D04），整体生命周期保持LIFE01，其他端保留现有架构。
从实施文档M0/M1开始推进：保护已有未提交修改，检查工具链，建立独立Windows工程，验证真实视频宿主、缩放、输入和关闭行为；不要先重写全部页面或改视频引擎。
对已授权且可逆的实现和测试自主推进。仅在真正影响功能、生命周期、数据或部署的取舍上按C编号提出具体选项，并继续独立工作。
标明源码事实、建议方案、已验证结果和待验证项；完成后更新进度与决策文档，提供测试命令、结果及下一步。
```
