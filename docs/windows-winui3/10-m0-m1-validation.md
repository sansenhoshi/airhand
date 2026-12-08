# 10 M0/M1 首轮实施与验证记录

日期：2026-12-04，Asia/Shanghai。源码起点 `122f1709c7cf418d71638e43b6fd1c34e6111b6d` 加现场已有工作区。本文记录本轮实际证据；不覆盖 [baseline.json](baseline.json) 的历史事实，也不表示整个 M1 或 LIFE01 已通过。

## 1. 结论与范围

- **M0 构建基础已落实**：增加独立 [client-windows](../../client-windows/README.md) 工程、NuGet 锁文件、可重复构建/原生回归/GUI 冒烟/真实认证视频测试入口。旧客户端的截图和同机性能基线仍未补齐。
- **M1 已从空白进入真实视频纵向原型，尚未完成**：现有 MF 解码和 D3D11 颜色/呈现代码可以用于 WinUI `SwapChainPanel`。本机真实采集/编码/认证/解密链路已送入该宿主；同时完成文件码流、静态纹理 Resize、尺寸合并及部分资源关闭测试。
- 正式输入所有权、系统键/IME/长 Esc、跨屏 DPI/点击坐标、全屏、多显示器切换、完整 LIFE01、安装升级和性能对照仍未验收。没有以文件回放代替真实认证测试，也没有以真实认证测试代替以上未完成项。
- 原型与旧正式入口并存；没有发布切换、生成/安装新安装器、改变服务配置、读取/导入用户身份，或替其他端迁移框架。

## 2. 现场与工具链

| 项目 | 实际记录 |
|---|---|
| 仓库 | `E:/MyProject/RemoteDesktop/airhand`，分支 `main`；父目录不是 Git 根 |
| 初始工作区 | 五个包/版本文件已修改；AGENTS 与规格目录未跟踪。原修改保留，未 reset/clean/stash 或重写版本 |
| 启动规格检查 | exit 0；66 surfaces / 22 conflicts / 38 cases / 138 source hashes，无漂移 |
| Windows / GPU | Windows `10.0.26300`，NVIDIA GeForce RTX 4070 Ti SUPER，驱动 `32.0.16.1088`；另有已有虚拟显示适配器 |
| 最终 .NET | SDK `10.0.302`，MSBuild `18.6.11`，目标 `net10.0-windows10.0.19041.0`，x64；运行时 `10.0.10` |
| WinUI 依赖 | `Microsoft.WindowsAppSDK.WinUI 1.8.260803003`；Base `1.8.251216001`、Foundation `1.8.260803002`、InteractiveExperiences `1.8.260708001`；见新锁文件 |
| Windows SDK | 本机 C++ headers/libs `10.0.26100.0`；NuGet BuildTools `10.0.26100.4654`；目标最低平台 `19041` 尚非旧 OS 实测 |
| C++ | Visual Studio 2026 Build Tools `18.8.1`；MSVC tools `14.51.36231`，x64 |
| Node / Rust | Node `v24.22.3`；Cargo `1.100.1`，复用 `../.airhand-build/cargo`、`rustup` 和 `desktop-target` 缓存 |
| 桌面 / DPI | GUI 实际启动；窗口 `GetDpiForWindow=120`（125%）；截图 `960×640` 物理像素，正常 XAML 文字覆盖真实 GPU 文件解码画面 |

本轮先用已安装的 .NET 8 验证工程能构建，最终已改为本机 .NET 10 并重新构建、运行 HEVC 冒烟和真实认证视频测试；最终环境以上表及后述日志为准。没有安装 WinUI 模板、机器级 Windows App Runtime 或全仓升级依赖。

## 3. 实现与所有权

### 3.1 独立 Windows 工程

[Airhand.WinUI.csproj](../../client-windows/Airhand.WinUI/Airhand.WinUI.csproj) 使用 WinUI、`WindowsPackageType=None`，Windows App SDK app-local；.NET 依赖本机运行时。这只是 C14 实验配置，不是生产部署决策。SDK 传递依赖中有 WebView2 包，不代表创建了 WebView 或同意终端 WebView 阶段例外；当前窗口仅用 XAML/DirectX。

[build.ps1](../../client-windows/build.ps1) 默认锁定还原，不执行旧 `npm ci`、Tauri 打包或安装动作；`-NativeTests` 增加原型 ABI 和两种交换链的颜色回归。工程不是根 Cargo workspace 的成员，Windows 依赖不加入其他端必经构建路径。

### 3.2 D04 视频核心复用与 C04 宿主

对 [viewer.cpp](../../client/src-tauri/src/native/viewer.cpp) 的改变限定于 `Graphics`：新增可选 composition 初始化和物理尺寸来源；默认参数仍走旧 HWND 路径。MF `Decoder`、BT.709 studio NV12 → full RGB、禁用自动增强/滤镜、D3D11 video processor 的代码保持一套。

原型 [presenter.cpp](../../client-windows/native/presenter.cpp) 与旧原生回归一样直接编译包含该实现，尚未把整个 Tauri crate 当成 DLL，也没有大规模抽目录。Composition 使用 `CreateSwapChainForComposition`、flip sequential、stretch；原路径继续使用 `CreateSwapChainForHwnd` 和其原有 swap effect。

UI 只提交 `DIP × CompositionScale` 的最新物理尺寸与缩放。渲染线程以一个最新值槽合并旧尺寸、设置 inverse scale matrix，并在 Resize 后重绘保留的 GPU texture；没有等待新编码帧，也没有调用远端400ms编码尺寸策略。`create/close` 的初始化等待/线程 join 都放在后台；XAML 线程只做绑定/解绑及轻量状态访问。

文件输入仅用于诊断，带 AUD 的 Annex B 文件按60fps节拍提交现 MF decoder；不是实时网络测速。实际网络包通过另一个独立忽略测试接入，见下一节。

### 3.3 真实认证视频测试，正式桥接仍未收敛

[authenticated.rs](../../client-windows/tests/authenticated.rs) 只在现有 `e2e.rs` 的 Windows 单元测试编译：

```text
现有本机 HostService 屏幕采集/编码
  → 本轮源码构建的 loopback relay + 现有配对/加密握手
  → 现有 ControllerService / SessionUi 解密视频包
  → 测试专用私有命名管道（压缩 AU 和既有媒体包头）
  → WinUI 原型的原生队列 → 同一套 MF Decoder / D3D11 Graphics
  → SwapChainPanel
```

两视图接收同一条认证会话的码流，关闭附属测试视图后主视图继续。测试断言源端始终只有1个控制端会话，显式 Disconnect 后会话归零，而测试被控端仍 Connected。

管道只是为了在正式桥接尚未确定前取得真实视频证据，**不是 C01/C16 采用前后台多进程的决定**。测试配置 `config::path()==None`，测试身份不落盘，不读取已有配置、DPAPI 或配对记录；音频、剪贴板和远端输入关闭。ACK 在原生压缩队列接收后返回；最终生产接口仍需和现解码消费/关键帧、取消及流控契约收敛，不能把该测试吞吐当成生产延迟。

### 3.4 C20 资源、关闭和空闲

[VideoWindow.cs](../../client-windows/Airhand.WinUI/VideoWindow.cs) 用 SafeHandle 和窗口代际防止初始化完成后复活已关窗口；关闭先停 UI 定时器、解除 XAML swap-chain 绑定，再后台释放原生资源。原生无 native→C# 委托回调；压缩队列限制包含正在送交 MFT 的 AU，避免重试越过预算。

原型的隐藏 lifetime anchor 只保证异步清理结束后才退出测试 UI。它没有托盘/控制台/服务功能；不据此宣称验证了无窗口托盘重开或选择了正式 C01 方案。正式 LIFE01 没有被实验替换。

## 4. 实际命令、结果和证据

以下路径均在仓库外 `../.airhand-build/winui3/` 下；时间戳目录为 UTC，本文日期使用 Asia/Shanghai。日志、截图、临时证书和二进制不提交到 Git。

| 命令/检查 | 结果 | 证据 |
|---|---|---|
| `node docs/windows-winui3/scripts/check-spec.mjs`（修改前） | exit 0，完整通过 | 首轮终端输出 |
| `cd client; node node_modules/typescript/bin/tsc --noEmit` | exit 0 | 本轮终端输出 |
| `cd client; node --test tests/*.test.ts` | exit 0，172 passed，0 failed | 本轮终端输出；故意失败路径有预期诊断输出 |
| `./client-windows/build.ps1 -NativeTests` | exit 0，WinUI 编译0 warnings/0 errors；原生 ABI/合并/双宿主隔离/反复释放通过 | 最终构建目录 `20261204-112922-116Z/`；`native-tests.log` |
| `./client-windows/build.ps1`（最后诊断文案调整后） | exit 0；默认 locked-mode 还原、.NET10编译0 warnings/0 errors、原生DLL编译通过 | `20261204-113632-408Z/restore.log`、`build.log`、`presenter.log` |
| `-NativeTests` 颜色回归 | HWND 和 Composition 各跑16色块、四组放大/缩小尺寸；滤镜关闭、processor复用及像素误差阈值3内，failures=0 | 同目录 `color-hwnd.log`、`color-composition.log` |
| H.264 双窗文件 GUI 冒烟 | exit 0，各120帧；保留纹理缩放、hide/show、关一窗、创建中关窗、空闲无轮询通过 | `20261204-112517-703Z/smoke.json`（初期 .NET 8）；最终 .NET 10 的 H.264 GUI另有下述截图与认证视频 |
| `./client-windows/build.ps1 -UpdateLock -NativeTests -Smoke -Fixture …/test-1440p60.hevc` | exit 0；最终 .NET 10 构建、HEVC 双窗120帧、资源与静态 Resize 冒烟通过 | `20261204-112922-116Z/smoke.json` |
| `./client-windows/test-authenticated.ps1` | exit 0；1 passed；转发61包、WinUI主视图解出60帧、关附属窗后仍单会话；断开后测试 host 在线 | `authenticated-20261204-113641-673Z/authenticated.log`、`winui.json` |
| `cargo test --locked --lib`（现桌面库） | exit 0，146 passed / 0 failed / 27 ignored；3个现有 dead_code warnings | `desktop-tests.log`；使用已有缓存、MSVC，测试编译默认 relay 环境设为本地14433 |
| 现有 `native-cursor.cpp` | exit 0，failures=0 | `regressions/native-cursor.log` |
| 现有 `native-buttons.cpp` | exit 1，`FAIL real native focus acquired`，未继续验证按键边沿 | `regressions/native-buttons.log`；另从 HEAD 原始 viewer 在临时目录重建，同样 exit 1、同一断言失败，见 `focus-baseline/result.log`、`current-result.log`；不能当成本轮通过或直接推断 WinUI 输入正确 |
| `./client-windows/tests/capture-preview.ps1 -Fixture …/test-1440p60.h264` | exit 0，PrintWindow截图；已查看图像：完整窗口、120帧文件画面、普通XAML文字叠层可见 | `preview.png`、`preview.json`；最终 .NET 10，960×640，DPI120 |
| `git diff --check` | exit 0 | 本轮终端输出 |

Resize原型本轮提交2,001次请求，实际应用2次，最终代际2,001、1111×777；这是合并请求的单次结果，不是帧时间/输入延迟测量。HEVC静态画面冒烟中 Frames 保持120，Presents 121→122，942×503→1082×623；静态后350ms内 WorkerWakeups未增长。没有将这些计数转化成“更丝滑”性能结论。

### 历史源码基线的预期漂移

修改后规格检查应为 exit 1，仅报：

```text
Source drift: client/src-tauri/src/native/viewer.cpp
Source drift: client/tests/native-color.cpp
```

第一个是新增可选 Composition 交换链和几何来源，第二个是给同一颜色回归加 `--composition` 模式；均为本轮有意改动。未改138条历史源摘要或 `evidence`，只定点把本文加入 documents 注册。其他文档链接、66条覆盖、22项冲突、38项验收和原有五个版本文件的源摘要应继续一致。`e2e.rs` 的4行测试模块注册并非旧138条源摘要的覆盖对象，另在 Git diff 中核验。

## 5. 验收范围与剩余冲突

| 规格/用例 | 本轮能证明 | 尚不能证明 |
|---|---|---|
| SES02 / AV01 / C04 | 文件和本机真实认证码流经既有 MF/D3D11 到 WinUI；两个交换链模式的像素色彩回归 | 生产连接入口、设备丢失/恢复、动态格式/分辨率切换、远端同机对比性能 |
| A15 / C04 / C21 | 静态纹理缩放不等新帧，最新尺寸合并 | 持续手拖/最大化/还原的 t0–t4 分段时延和长期帧间隔 |
| A16 / A17 / C08 | 单会话两测试视图；关附属测试视图不新认证/不结束源会话 | 不同设备各自会话、实际屏幕归还与切屏、多屏拼接、各窗全屏 |
| IN01–IN03 / A18–A21 / C03/C18 | 原型没有注册远端输入；本机输入框存在，不会通过本原型转发按键 | 正式捕获/释放、系统组合键、IME、长 Esc；旧侧键回归在基线与当前均卡前台断言，需可控交互桌面复验 |
| A22 / C19 | 125%布局样本与 inverse scale matrix；静态截图没有把 DIP 当纹理像素 | 100/150/200%与跨屏、鼠标落点/热点/裁剪坐标 |
| A35 / C01/C20/C22 | 原生初始化中取消、单窗隔离、显式断会话后测试 host 继续在线 | 控制台确认取消/同意、保存中关闭、无窗口托盘重开、停服务失败、注销/升级 |
| C14 / C16 / A36/A38 | Windows工程独立；测试接口没有进入根workspace/正式发布；旧前端与桌面库测试通过 | 正式宿主进程/ABI选择、安装升级、旧OS、其他端实机构建与协议回归全矩阵 |

## 6. 决策与下一步

本轮落实用户已授权的 M0/M1 实施，不新增功能删减、身份格式、安装方案或生命周期语义选择。D04不变；SwapChainPanel只通过部分原型验证，尚未选为最终宿主。C01/C14/C16/C22不因测试通道而结案。

下一轮按以下顺序继续，无需重做已完成的空壳/码流实验：

1. 将 C03/C18 的 InputOwner、物理键/指针、失活释放与长 Esc 接入同一真实会话；真实输入正确性测试避免向当前同机测试桌面执行系统快捷键。菜单关闭的焦点取舍如要改变体验，按 C03 给出具体选项。
2. 对 C19 补每窗口 DPI/输入坐标与实际显示器视图归还；加入动态分辨率/codec、device-lost恢复；采集持续Resize的分段时间、帧间隔与资源计数，比较旧同机基线。
3. 在保留 LIFE01 的条件下收敛正式宿主与会话接口（C01/C16/C22），补取消、ACK/关键帧、资源所有权与回调契约；若真的需要改变产品进程拓扑，再列同进程/独立宿主的具体影响供选择。
4. 补托盘无窗口重开、控制台确认/保存关闭和服务状态；C14只在需要部署取舍时逐项讨论，不把本实验 app-local 输出当成正式安装决定。

## 7. 本轮核对的官方接口依据

使用1.8版本文档及实际还原的NuGet组件，不据“最新”推断接口：

- [WinUI 1.8 SwapChainPanel](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.controls.swapchainpanel?view=windows-app-sdk-1.8)：CompositionScale、XAML互操作、UI线程绑定和透明/采样限制。
- [CreateSwapChainForComposition](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgifactory2-createswapchainforcomposition)：Composition所需flip sequential与stretch设置，旧ForHwnd对象不能原名替换。
- [ISwapChainPanelNative::SetSwapChain](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/win32/microsoft.ui.xaml.media.dxinterop/nf-microsoft-ui-xaml-media-dxinterop-iswapchainpanelnative-setswapchain)：原生交换链绑定；实现使用WinUI 3的接口IID。
- [实际WinUI NuGet包](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.WinUI/1.8.260803003)：依赖版本已写入新工程锁文件；仅还原需要的WinUI组件，没有采用会额外拉取AI/ML等组件的完整聚合包。
