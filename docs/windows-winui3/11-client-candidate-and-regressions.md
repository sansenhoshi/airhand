# 11 Windows可运行候选与回归记录

日期：2026-12-04，Asia/Shanghai。本轮在10的原型上继续实施；这是功能迁移和回归记录，不能据此把未验收条目标为完成。当前阶段已有真正连接入口与独立同进程核心，不再只依赖文件回放或上一轮测试管道。

## 1. 本轮范围

- 独立Release版WinUI控制台：控制码/配对码、严格邀请解析、已保存设备读取、连接窗口去重、本机信息、托盘及关闭确认的基础路径。
- 独立 `client-windows/core` C ABI库：复用既有Rust会话、DPAPI/配置、信任与重连凭证、HostService/已装服务及剪贴板提供器。没有把AppHandle或Rust对象地址当公共契约；句柄是整数ID、缓冲区由调用方拥有、无native→C#委托回调。
- 新增桌面键盘钩子/指针映射、长Esc释放、失活释放、源/窗口代际、GPU设备恢复握手。UI不等待解码/GPU/网络或线程join。
- 按用户选择D06，仅终端阶段采用本地WebView2/xterm.js；其他界面仍为WinUI。真实ConPTY、Unicode输出和消费后ACK已经接通。
- 已接入原生Opus/WASAPI播放和显式开启的麦克风；它们不借用终端WebView。纯解码/增益模型和默认播放端点静音写入已通过，麦克风不会在测试中擅自采集；未完成的设备/远端验证仍明确保留，不等于AV02/AV03全用例通过。

## 2. 数据、进程和生命周期边界

正常启动优先从已安装服务/当前用户安装记录定位原 `config.toml`。新宿主必须在任何配置lazy值初始化前选定并校验原路径；不会因C#程序目录不同自动生成另一套身份。配置选择在本进程固定，切换安装上下文需重启，旧账号条目和加密格式由原后端保留。

仍是一个WinUI UI/控制端进程，加上原来已有的Windows服务/agent；终端WebView运行时进程是D06已选例外。旧Rust库尚有Tauri编译依赖，本轮是渐进门面，不宣称M2最终解耦完成。

有可定位配置时，普通启动可仅驻留托盘；`--console`显式打开控制台。没有可定位配置时展示选择入口。关闭控制台结束它的桌面/终端，等待保存后保留被控端和托盘；托盘退出尝试停止所属服务，失败保留客户端并报告，不谎报停止。安装升级流程尚未切换。

测试始终使用 `--isolated-config`、独立loopback relay和临时配置。隔离模式在真实解密后的注入入口记录输入，永不注入本机键鼠；不启动物理麦克风。原已安装 `Airhand` 系统服务在这些测试期间保持Running（PID34892，现场记录，不是永恒标识）。

## 3. C09已选择与实现

D06：用户于本轮明确允许“仅终端暂用WebView2/xterm.js，其余界面WinUI，后续移除依赖”。没有把整页控制台放进WebView。

终端沿用仓库已锁定的 xterm 6.0.0、FitAddon 0.11.0、Unicode11Addon；本地静态资产通过受限虚拟host加载，不开开发HTTP服务器或CDN。只暴露终端输入/尺寸/消费确认与用户明确复制粘贴的桥；配置、身份、配对和resume token留在原生层。导航、新窗口、下载和网页权限均受限，使用临时userdata和InPrivate profile。

`TerminalPane`保留同设备多终端、与桌面并存、恢复token/offset、15秒打开超时、80ms远端resize合并、32KiB/30ms消费确认、字体阶梯、Ctrl+C复制/中断区分及右键复制/粘贴。消费确认只来自xterm.write完成回调，不在收到输出时提前ACK。

VtNetCore 1.0.30仅在仓库外研究目录验证，未引入主工程。其“中”光标列实测为1，期望2；“中A”为2，期望3，不符合TERM Unicode列宽要求。因此没有将“有VT解析库”等同于已验证的原生终端。

## 4. 已取得的实际证据

原始记录默认在 `../.airhand-build/winui3/`（仓库外、时间戳为UTC）。下面为已运行记录；后续代码调整会继续更新最后有效构建与包校验。

| 检查 | 实际结果 | 证据 |
|---|---|---|
| Release WinUI构建 | .NET10/WinUI1.8；C#0 warnings/0 errors；Rust核心链接成功，保留3个原有dead_code warnings | `20261204-134320-773Z/`等构建日志 |
| 原生ABI/几何合并/资源释放 | 通过；2,001次请求现场处理2次、最终代际正确；当前presenter ABI v3 | `20261204-125058-859Z/native-tests.log` |
| HWND及Composition色彩回归 | 两路径16色块/四尺寸、禁用滤镜、processor复用及阈值3内通过 | 同目录 `color-hwnd.log`、`color-composition.log` |
| 输入所有权策略 | 物理键映射、失活releaseAll、注入标记、长Esc和溢出安全通过；未注入OS键 | 同目录 `input-tests.log` |
| 坐标/邀请模型 | 53 assertions通过，含100/125/150/200%数学映射、黑边/拖动及邀请边界 | `tests/ModelTests`本轮终端输出 |
| 已有侧键真实WndProc回归 | 修复测试的前台队列取得方式后19项PASS，确实取得前台焦点，未伪造captures/未SendInput | `focus-fixed/result.log`；基线失败保留在10 |
| 自带核心真实认证视频 | Release自己的ControllerService/HostService/relay链路、MF/D3D11真实呈现 | `candidate-20261204-130851-946Z/candidate.json`等 |
| 加密输入顺序/侧键运输 | Ctrl/key down/up、鼠标及release到真实解密后的测试注入器，顺序通过；OS注入关闭 | `candidate-20261204-135309-871Z/candidate.json` |
| 设备恢复 | 受控重置后UI解绑、渲染线程重建、UI重新绑定/关键帧请求及继续呈现通过 | 同记录 `DeviceGeneration 1→2`、`DeviceRecoveries=1` |
| 取消和LIFE01子集 | 8次启动前取消不复活；关全部控制端/控制台后host仍在线；托盘协调路径重开后复用原身份重新连接（未独立断言设备持久化，修正见12） | 同记录；不等于完整物理托盘/服务升级验收 |
| 真ConPTY→xterm | 远端计算得到42、中文/emoji双向输出；25,000行累计1,754,666 bytes，received/consumed/acked一致 | `candidate-20261204-134914-201Z/candidate.json` |
| 两终端与桌面并存 | 同设备总3会话，关闭第二终端后剩2，第一终端仍open | `candidate-20261204-135309-871Z/candidate.json` |
| 原生音频纯模型 | stereo Opus解码、增益/静音与有界播放缓冲通过 | `audio-model-tests.log` |
| WASAPI实际端点 | 默认播放设备共享模式打开、48kHz stereo静音写入通过；未播放测试音 | `audio-device-test.log`，1 passed |
| 最后有效Release闭环 | 普通后台无控制台启动、原身份重开、设备恢复、8次取消、真实终端/双终端与桌面并存全部通过 | `candidate-20261204-143245-572Z/candidate.json`；最后构建 `20261204-143232-432Z/` |
| 终端真实截图 | 已查看真实PTY输出尾部与AIRHAND_TEST提示符，无模拟输出替代认证/PTY证明 | 同目录 `terminal-real.png` |
| 包内入口与清单 | 打包后二进制与测试hash一致；274个文件清单通过；包内实际启动控制台并关闭，进程exit 0 | 本轮终端输出；原服务仍Running/PID34892 |

## 5. 实施中修复的问题

1. 逐键创建Tokio任务可能使keyup/releaseAll越过keydown：输入、ACK与取消改为按调用顺序进入既有队列。
2. 窗口先关闭、异步connect任务后注册会复活：窗口ID取消墓碑及可取消连接防止迟到注册。
3. 旧网络回调、原生队列帧和旧键事件可能污染新连接：每次连接独立route、原生stream epoch、呈现epoch和输入epoch；不复用旧回调目标。
4. GPU设备移除会永久停止视频：新增有界恢复、UI解绑确认、后台资源重建和重新绑定；记录API/HRESULT与GetDeviceRemovedReason。曾出现一次真实0x887A0005，原驱动根因尚未确定，不宣称驱动问题消失。
5. 关闭控制台未等待保存、退出先断链后关PTY：等待保存门闩，并先发送terminalClose，再结束控制端和后台。
6. 同设备终端被桌面去重逻辑误拒绝：区分desktop/terminal绑定，只对桌面去重。
7. 终端大量输出导致无用侧栏重建、旧延迟任务越过重连：输出不触发整页刷新，所有延迟恢复按route校验；定时器释放注册。
8. 原生侧键回归受Windows前台限制失败：测试临时附接真实前台队列，完成后恢复；未改生产输入判定以伪造通过。
9. 单实例失败分支泄漏mutex handle：及时CloseHandle，既有互斥语义不变。

## 6. 当前仍未达到完整成品标准的部分

- Windows完整控制中心、显示器弹出/归还与多屏、原始/缩放/滚屏、游戏相对鼠标、光标形状/热点、手柄/触摸/笔及所有快捷键入口尚未齐备。
- 原生声音/麦克风已在接入，仍需真实双机听感、抖动/同步、权限拒绝/拔插和远端busy矩阵；测试不会擅自录用户语音。
- 设备在线/预览、重命名/移除、服务器编辑、全局语言/主题和旧Web偏好导入、更新和安装链路仍需收敛。
- 终端的IME/选择/粘贴与备用屏幕全矩阵仍需GUI验收；D06只授权阶段例外，最终移除WebView仍在计划内。
- 正式NSIS安装升级、服务/驱动、系统注销/升级原因、停止失败和旧OS/其他端完整回归尚未验收。可运行包不自动替换已装客户端。

## 7. 复现入口

```powershell
./client-windows/build.ps1 -Core -Configuration Release
./client-windows/test-candidate.ps1 -Configuration Release
dotnet run --project client-windows/tests/ModelTests/ModelTests.csproj -c Release
# 仅文件码流隔离诊断仍可用：build.ps1 -Smoke -Fixture ...h264/.hevc
```

关键入口：`Airhand.WinUI/ClientShell.cs`、`VideoWindow.cs`、`TerminalPane.cs`、`core/src/lib.rs`、Rust `windows_client.rs`和`windows_audio.rs`。主程序普通后台启动，`--console`打开控制台；`--isolated-config`专用于隔离验证。

## 8. 接口依据

- WinUI1.8 SwapChainPanel与Win32 CreateSwapChainForComposition：10中的官方资料；设备恢复另核对 [Direct3D设备移除处理](https://learn.microsoft.com/en-us/windows/uwp/gaming/handling-device-lost-scenarios)。
- [WebView2 WinRT 1.0.3179.45 Environment](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2environment?view=webview2-winrt-1.0.3179.45)：实际WinRT API为CreateWithOptionsAsync，不混用WPF/WinForms的CreateAsync重载。
- 输入和音频以同版本Windows SDK声明及仓库现有Win32/WASAPI实现核对。没有为文档绿灯重写历史source hashes。

## 9. 本地交付包

仓库外 `E:/MyProject/RemoteDesktop/releases/`：

- 目录：`Airhand-WinUI-Candidate-20261204-224349-x64/`。
- ZIP：`Airhand-WinUI-Candidate-20261204-224349-x64.zip`，37,707,479 bytes。
- SHA-256：`86478483F618EEC1FC24F22445466D279B406DEEB83254126A62124DC68AF8CF`。
- 解压整个目录，运行 `打开控制台.cmd`；普通exe按已找到原配置后台启动，`--console`打开控制台。入口支持附加参数。
- 本机依赖.NET10 x64运行时；Windows App SDK资源随包，终端需要WebView2 Runtime。当前机器已验证具备；没有执行安装器或替换原服务/驱动。
- 包含应用许可证及xterm组件许可证，不含config.toml、PKI、日志、测试数据或PDB。清单记录每个文件hash，打包脚本拒绝测试后发生变化的关键二进制/终端资产。

这是明确标注缺口的可运行候选，不是原功能完整迁移的正式成品。6中的剩余项仍需继续实施和验收。

## 10. 工作区与历史基线

原有package.json、package-lock.json、Cargo.lock、tauri.conf.json的启动基线hash保持一致；Cargo.toml保留原0.4.4版本修改，只追加本轮winui-host feature。未重置工作区、未提交、未改其他端入口。

当前规格检查exit 1仅有以下8个有意源漂移；12份文档、66条覆盖、22项冲突、38项验收、其余历史摘要无新增结构错误：

```text
client/src-tauri/Cargo.toml
client/src-tauri/src/config.rs
client/src-tauri/src/lib.rs
client/src-tauri/src/native/viewer.cpp
client/src-tauri/src/single_instance.rs
client/src-tauri/src/winsvc/mod.rs
client/tests/native-buttons.cpp
client/tests/native-color.cpp
```

新windows_client/windows_audio、host输入隔离缝与WASAPI输入方向适配等不全在原138个摘要中，另由Git diff与本轮构建/测试覆盖；不能把历史hash检查当成全部新代码的验证。


2026-12-05续接：本轮UI还原、设备保存缺陷及直接回归断言见[12](12-ui-restoration.md)。本文件的包和最后有效构建是该轮历史结果，不是后续源码的最新测试证明。
