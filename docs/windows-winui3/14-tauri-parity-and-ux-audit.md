# 14 Tauri功能对照与WinUI UI/UX审查

后续实施：用户指出的在线/快照、配对控制端、相对鼠标/光标/触摸三组缺口已接入，当前候选与本轮证据以[15](15-presence-pairing-and-pointer.md)为准；本文初轮测试和D20记录保留历史含义。

日期：2026-12-07，Asia/Shanghai。候选/证据目录用UTC命名，初轮记录以20261206开头，后续页签修正以20261207开头。本轮按用户要求对照Tauri与WinUI官方文档补实现；继续D04、D06、D10、D18、D19和LIFE01，不代表正式发布或全量迁移完成。

## 当前候选与启动

当前候选：`E:\MyProject\RemoteDesktop\.airhand-build\winui3\stage-20261207-034201-921Z\app-Release`，最新三组功能与验证见15；取消TabView强化轮廓及D20仅记普通宽高/重连窗口化保持。初轮功能候选为stage-20261206-212328-040Z。根目录`启动WinUI测试.cmd`或PS7执行`./run-winui.ps1`会选择当前源码指纹匹配的候选。已有不兼容实例须由用户手动退出，脚本不结束进程或服务；本轮不做安装包。

初轮构建C#/WinUIAnalyzer为0 warnings、0 errors；Rust3条既有dead_code警告。下列初轮证据的core/presenter均ABI3，core SHA256为`DC8D4455CD5FFF7BFD946468DC3AD4BE8F0745D7B3B4603C27A1446C40E70D2D`，presenter为`BC5D0D54114C5EBAD5349121DBF6002B7902656F5A6DB02987A81D9526673D73`。15的元数据/输入接入已更新DLL与输入ABI，当前hash见15；没有替换视频引擎。

## 本轮实际实现

### CC04 / IN04 显示比例与原生滚动

依据Tauri `session.ts::setScaleMode`、placement、frameSize和ZOOM_LEVELS。新增`VideoViewLayout.cs`、`SessionViewport.cs`：适应窗口、实际大小1:1、150/200/250/300/350/400%放大、ScrollViewer原生滚动条和中心保持。1:1按实际解码帧像素/本机DPI计算，不能拿显示器元数据代替解码尺寸。

视频面板与输入层在同一缩放/滚动空间。本地放大使用变换和滚动范围，不创建四倍宽高的GPU后台缓冲、不重连、不请求关键帧；交换链几何不再混用本地放大比例。源尺寸变化合并排队，保留现MF/D3D11呈现路径。自动/边缘滚屏未接入，未提供虚假的可选项。

### CC08 / IO01–IO02 剪贴板、文本与文件

`SessionOperations.cs`接回每会话ClipboardSync，重连重新提交当前选择；保留原后端多会话仲裁，没有另写基于简单焦点布尔值的同步器。发送文本是独立动作，不要求同步开启，也不伪造Ctrl+V：用户点击时读取剪贴板，CRLF→LF→CR，按512个Unicode标量分块，不拆emoji代理对；局部失败显示已提交字符数，回执仅说明进入输入队列。

使用当前SDK的`Microsoft.Windows.Storage.Pickers`提供文件/文件夹选择，仅视频区域接受实体文件拖放；无路径虚拟项提示先落盘。菜单明确“发送文件（远端粘贴）”，公告不等于已上传/下载。

`windows_client.rs::execute/offerFiles`校验目标和绝对路径，在线程池构建既有LocalFs，IO后重新校验SID，再调用既有ControllerService::offer_files。沿用原VFS/路径/符号链接安全规则，没有新协议或直接远端写盘通道。只读验证禁止读取用户剪贴板、实体选择器及真实文件公告。

### CC09 / IN02 工具与对端系统动作

`SessionTextInput.cs`及原生菜单覆盖Tauri的Windows9项、Linux8项、macOS7项组合；按序按下、逆序释放，并加释放边界。仅显示对端实际报告的系统动作，移动端不硬套PC组合键。

关闭窗口/退出应用/锁定等使用默认取消的ContentDialog，确认后再次核验SID和route。没有虚构Ctrl+Alt+Delete/SAS能力，没有把队列接收显示为远端执行完成。物理键盘归属和Mac Ctrl/Command交换仍未全量验收/补齐。

### CC06 防窥能力与真实状态

新增`PrivacyStatus.cs`、`SessionPrivacy.cs`：对端报告已知状态才显示“安全与防窥”。区分unavailable/notAllowed/off/starting/on/failed；不可用禁用并解释，失败保留detail，Windows/macOS原因不同。连接详情保留完整作用/恢复说明，开启中/开启/失败使用持续提示。

开关以对端状态为准，提交开启/关闭不等于已生效。重连沿用现有privacy握手字段保留意图，新事件仍是权威；未知未来状态隐藏旧入口。真实屏幕遮蔽、虚拟显示器、键鼠阻断和断开恢复均由原后端处理，本轮没有自动启用、安装驱动或调整生命周期。

### V05 / SES 状态与详情可达性

- 原生`StatusNotice`在控制台页面滚动区外的Auto行；错误/成功/信息分开，关闭后释放布局。修复保存多屏偏好后仍显示红色错误的问题。
- `PeerFeedback`和会话InfoBar接采集/声音失败及恢复、权限、无显示器、Wayland、AWDL、WindowsToGo等事件；恢复只移除对应提示，重连清除旧提示。
- 连接详情改为有界原生ScrollViewer，长设备名、编码能力、码及切屏计时可滚动读取。D19紧凑顶栏和TabView保持。
- 修复异步会话竞态：请求提交前后都核验SID/route；旧会话迟到回执不能再改新会话本地开关。加入等待回执时更换SID的回归。

## 覆盖与剩余矩阵

以下按页面/能力分组；“已接入”不代表整项实机验收通过。原66项规格与A01–A38保留于08，不能用本表代替完整验收。

| 范围 | Tauri/核心依据 | WinUI当前事实 | 仍需实施或实机验证 |
|---|---|---|---|
| V01–V07 | ui.css、styles.css、ui.tsx | 原生控件、浅深主题、布局/状态，本轮截图已查看 | 全对比度主题、讲述人、键盘遍历、长英文/减少动画；既有硬编码色和资源化债务 |
| CON01/05/06 | ConnectView、devices/store | D15导航及15的presence订阅/按需PNG快照已接，区分未知/离线/未配对 | 真实服务器能力与双端快照验证；本轮GUI保护暂停 |
| CON02–04 | actions、connection-share | 已有真实中继握手与连接/配对/邀请/桌面去重 | 本轮未重跑真实网络/信任全矩阵 |
| CON07–09 | DeviceDetail、设备/信任服务 | 15已接真实快照路径、配对控制端详情、key+since确认撤销 | 真实host/服务持久化、失败恢复与GUI验收 |
| SET/SRV | AppMenu、server-config、CustomQuality | 主题、测试模式、本机相关设置、号码、默认画质、解码、服务器/指纹/强制中转与路径 | 全窗口语言资源、C13旧Web偏好导入、后端设置完整往返 |
| SES01、CC01–03 | SessionView、QualityPanel | D19稳定顶栏、TabView、内容自适应级联、自定义画质和编码协商 | 双机实际编码/尺寸/边界全矩阵 |
| CC04、IN04 | frameSize/placement/ZOOM_LEVELS | 本轮补适应、1:1、六级放大、滚动条 | 自动/边缘滚屏，物理跨DPI/缩放点击落点 |
| CC05、AV02–03 | audio/mic与后端状态 | 原生播放、会话音量、麦克风基础路径和状态 | 音画同步开关/同钟测量与调节未等价；拒绝/拔插/听感/长期流控 |
| CC06 | privacy事件/命令 | 本轮补能力、状态、失败与重连意图 | 真实屏幕遮蔽、恢复、多控制端并发 |
| CC07、IN03/05 | input、capture/cursor | 15已接Raw Input相对模式、光标缓存/热点、10点触摸/笔接触与释放 | 真实硬件/DPI矩阵；C24保留协议，不支持笔属性及触摸非0流 |
| CC08、IO01 | ClipboardSync、sendText | 同步入口、Unicode文本；原生剪贴板沿用 | 文本/图片/虚拟文件、多会话仲裁与权限全矩阵 |
| CC09、IN02 | SessionView平台工具表 | 组合键、广告能力系统动作、危险操作确认 | Mac Ctrl/Command交换、物理系统快捷键 |
| IO02 | LocalFs、offer_files | 文件/文件夹公告、视频区域拖放、错误可见 | 远端粘贴/取消/大目录/权限；公告不是传输完成 |
| 显示器、SES05 | View/streams、PopoutView | D17容器交接、D18恰好双屏低清预热、页签本地提升 | 三屏以上预热/附属共享视图；现场秒切与升清性能 |
| PAD / 本地增强 | gamepad.ts、Canvas增强 | 没有用空开关冒充功能 | 原生手柄发现/映射/震动，本地图像增强 |
| TERM | TerminalView、PTY/xterm | D06仅终端阶段WebView2；已有真PTY/Unicode/流控子集证据 | 完整IME/选择/粘贴/备用屏/恢复及最终原生替换 |
| LIFE/SHELL/UPD | LIFE01、tray/winsvc、安装器 | 关闭范围保留；源码启动/私有配置/并排候选可用 | C14正式安装/更新/自动启动/注销/失败恢复；确认前不打安装包 |

## WinUI组件与官方依据

使用已读取的winui-design、开发/界面测试和winui-code-review技能及项目现有WinUIAnalyzer。沿用原生NavigationView、TabView、MenuFlyout/SubItem、Radio/ToggleMenuFlyoutItem、ScrollViewer、InfoBar、ContentDialog与文件选择器，不因框架默认行为改变LIFE01/D19。

- [Scroll viewer controls](https://learn.microsoft.com/en-us/windows/apps/design/controls/scroll-controls)：真实滚动范围/原生条/ChangeView；没有为ListView再包一层滚动器。
- [InfoBar](https://learn.microsoft.com/en-us/windows/apps/develop/ui/controls/infobar)：持续状态与可恢复问题用非模态提示；图标/文字区分状态。配置保存提示表达当前设置状态；文本/文件等操作回执仍用局部短提示。
- [TabView](https://learn.microsoft.com/zh-cn/windows/apps/develop/ui/controls/tab-view)：用户指定的静态标签模式；保留原生滚动/键盘行为。
- 已查WinApp CLI Gallery `gallery-scrollviewer-1`、`gallery-flyout-1`，并按实际恢复项目`client-windows/Airhand.WinUI`核验ScrollViewer/ChangeView、InfoBar与Microsoft.Windows.Storage.Pickers。仅安装26100 SDK元数据，不能据此宣称最低目标19041完整兼容。

已查看本轮控制台成功提示/设置、浅色主菜单、深色防窥、窄窗画质等截图。修复缺少入口、长详情不可滚动、错误埋在长页底部、成功误作错误、对端故障静默、旧回执串状态等问题。完整高对比度和屏幕阅读器验证未完成，截图不作为这两项的通过证据。

## 实际验证

证据根目录为`E:\MyProject\RemoteDesktop\.airhand-build\winui3`。目录时间戳均为UTC。

| 检查 | 实际结果 | 证据与边界 |
|---|---|---|
| `dotnet run --project client-windows/tests/ModelTests/ModelTests.csproj -c Release` | exit0，291项 | 四档DPI/七比例布局、中心、Unicode、组合释放、反馈恢复、防窥六态/未知态；纯模型 |
| `./run-winui.ps1 -StageOnly -StageCore` | exit0 | 最终stage-20261206-212328-040Z；托管0警告/错误，Rust3既有警告 |
| `test-console-navigation.ps1` | exit0，42项 | `navigation-20261206-211638-928Z/navigation.json`；stage211145，固定提示/滚动/成功态/清除及原导航；之后未改导航布局 |
| `test-video-handoff-ui.ps1` | exit0，85项 | `surface-ui-20261206-212157-337Z/handoff.json`，stage212128；真实MF/D3D11文件码流、缩放/滚动、模拟命令/防窥/迟到回执；没有网络核心/OS输入/真实剪贴板 |
| 控制中心浅/深/窄窗 | 全部exit0，26/26/28项 | `stage-20261206-212128-486Z/ui-assertions-20261206-212201-436Z`；菜单自适应/滚动/音量/画质/防窥事件 |
| 最终六级缩放菜单 | exit0，27项 | `stage-20261206-212328-040Z/ui-assertions-20261206-212416-183Z/control-center.json`；最终只补250/350菜单值，未改媒体/异步请求/深色窄窗样式，未重复无关阶段 |
| D19紧凑顶栏 | 本轮前段exit0，127项 | `header-20261206-210705-501Z`，stage210533；极端数字、四宽度、8屏滚动/拖动命中，之后未改其尺寸逻辑 |

GUI运行器保持共享互斥、空闲/前台检查、禁输入nonce/截止时间和PID/路径归属。没有读取真实剪贴板、打开实体选择器、发送真实远端键鼠/防窥命令或操作服务。原52项原生容器与2项输出屏障证据未因托管变更而重复执行。

最终静态与启动检查：`git diff --check`通过（只有既有LF/CRLF规范化提示），本轮目标文件无行尾空白；`./run-winui.ps1 -CheckOnly`选择最终stage并exit0，没有启动GUI/准备新配置。`check-spec.mjs`由仓库BuildTools的Resolve-AirhandNode定位可用Node执行，exit1且仅原8项历史源码hash漂移：Cargo.toml、config.rs、lib.rs、native/viewer.cpp、single_instance.rs、winsvc/mod.rs、tests/native-buttons.cpp、tests/native-color.cpp。15份文档的本地链接、66项界面、22项冲突、38项验收映射没有新增错误；未重采baseline或把该结果写为全绿。已核对候选core/presenter实际文件hash与上文一致。

## 2026-12-07 用户修正：取消TabView强化轮廓

用户明确要求不要强化轮廓。移除App.xaml中SessionDisplayTabItemStyle/SelectedStyle及SessionDisplays.cs中的选中样式切换、TabViewBorderBrush覆盖，恢复原生默认标签外观。设备名称宽度、统计数字隔离、显示器选择/切屏、键盘/滚动和窗口生命周期未改。已复核Gallery原生静态TabView样例方向。

当前stage-20261207-015639-222Z构建成功，C#/WinUIAnalyzer零警告/错误，Rust仍三条既有警告。`test-session-chrome.ps1`一次请求在创建窗口前被空闲保护暂停（desktop is in use），未取得本次截图/GUI通过结果，未重试或结束用户客户端；既有127项为历史证据。源码读回确认额外样式及资源覆盖为零。新一次`-CheckOnly`检测到已有不同版本客户端而按保护规则拒绝启动，用户手动退出后再由原启动入口选择新候选；上节启动检查exit0是初轮记录。

## D20 窗口大小记忆（2026-12-07）

按用户请求补充CON01/SES01/V04：原来ConsoleWindow和VideoWindow在Loaded阶段会再次强制900×700，现改为窗口尺寸恢复器；没有记录时才采用原默认值。

- `WindowSizePreferences.cs`只保存普通窗口外框DIP宽高，独立控制台及稳定身份散列索引的设备记录；依用户后续修正不再保存最大化标记。保存为`UserPreferences.WindowSizes`，位于既有当前账户`ui-settings.json`；源码为`%LOCALAPPDATA%\Airhand\WinUI-Dev`，正式WinUI为`%LOCALAPPDATA%\Airhand\WinUI`。不写原config.toml、不保存控制码/名称/原始hostKey。最多128设备条目，保持文件大小有界；旧偏好缺少该字段时兼容默认。
- `WindowSizeMemory.cs`只在普通窗口状态采样宽高，最大化/最小化/全屏均不覆盖。恢复按照当前窗口DPI换算，GetMonitorInfo工作区限制尺寸/位置，处理负坐标显示器。仅保存大小而非位置，必要移动只是避免越界。
- 控制台与设备相互隔离；设备认证后绑定稳定身份，改名/控制码变化不串记录。重连回到窗口化并沿用最近普通宽高，不从磁盘重置为较旧尺寸；若用户在等待连接时已调整窗口，优先保留本次调整。
- 750ms防抖、后台队列、共用UserPreferences保存锁与原子写入；控制台关闭/托盘退出显式flush，操控窗口在Released完成前等待保存；磁盘保存不阻塞UI线程。保存失败可见/记录，但不另开控制台或改变LIFE01。
- 生产尺寸恢复器禁止附加到AutomationLease场景，现有预览保持固定夹具尺寸且不读写用户尺寸。已核验当前恢复项目AppWindow.Changed/Size/MoveAndResize、事件标记与OverlappedPresenter.State/Maximize元数据；参考官方[AppWindow.Changed](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.windowing.appwindow.changed?view=windows-app-sdk-1.8)及[MONITORINFO](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-monitorinfo)。

验证：模型检查exit0共314项，新增四档DPI尺寸往返/小屏边界、最大化保留还原尺寸、最小化/全屏不覆盖、无效几何、设备/控制台JSON独立往返、旧格式、无效条目及容量边界。`test-console-navigation.ps1`在stage-20261207-021049-185Z上exit0、42项，证据`navigation-20261207-021200-072Z/navigation.json`；WinUI与WinUI-Dev两个真实偏好文件均核验hash未变。该导航夹具不宣称实际持久化/恢复已经GUI验收。

最终stage-20261207-021324-365Z仅继续加强窗口销毁后事件解除的容错，C#/WinUIAnalyzer零警告/错误，Rust三条既有警告，未重复无关媒体/菜单阶段。完整的真实设备关闭重开、物理跨DPI与最大化/全屏往返仍待实机核验；没有对用户运行中的程序做自动重启或用夹具数据覆盖真实偏好。

## 后续收敛顺序

### D20后续修正：只记宽高，重连窗口化（2026-12-07）

用户明确不要记最大化/最小化状态。移除WindowSizeSnapshot.Maximized及恢复时Maximize调用；旧JSON中的Maximized忽略，新序列化不含该字段。连接/自动重试前经PrepareWindowedConnection同步退出全屏/最大化/最小化并使用最近普通尺寸，Restore(false)不主动激活窗口，顶栏全屏标志同步。控制台重新打开同样仅恢复宽高。

315项模型检查exit0，含新增旧Maximized=true记录被忽略的兼容回归；先前DPI/独立设备/最小化全屏保护仍通过。stage-20261207-025553-219Z构建C#/WinUIAnalyzer零警告/错误，Rust仍三条既有警告。未重复无关导航/媒体阶段，42项导航为前轮结果；真实重连和物理DPI往返未在本轮自动操作。

按矩阵继续设备presence/配对详情与实际输入/光标，再处理自动/边缘滚屏、音画同步、手柄/本地增强、多屏附属视图；资源化/对比度/讲述人与页面共同收敛。双机/硬件矩阵保留真实证据，真实输入自动化仍需明确目标和操作序列。C13旧偏好、C14部署及真正改变语义的取舍继续按C编号提出，常规实现自主推进。
