# Windows WinUI 3 还原规格与迁移决策

基线日期：2026-12-04（Asia/Shanghai）。源码提交：`122f1709c7cf418d71638e43b6fd1c34e6111b6d`，同时包含编写时工作区中的未提交修改；逐文件摘要见 `baseline.json`。

## 目的与状态

本文档集先冻结现有 Windows 客户端的界面、交互与生命周期，再作为 C# / WinUI 3 还原的实现依据。其他平台保持现有架构。用户已允许为不能直接还原的部分寻找替代方式，并希望逐项讨论冲突和取舍。

**新会话实施先读[09实施与交接](09-implementation-handoff.md)和仓库[AGENTS.md](../../AGENTS.md)**，再按下面索引自主查阅对应规格、决策与源码。新会话的首轮任务和可粘贴提示见09。

**当前仍不是已完成的 WinUI 3 客户端。** 初始规格以源码为证据；后续实施已建立独立 Windows 工程，并跑通 MF/D3D11→SwapChainPanel 的文件码流和本机真实认证视频原型，取得实验窗口截图。实际完成范围、环境、失败项与未运行项见[10首轮验证](10-m0-m1-validation.md)。尚无旧/新性能对照，不把规格几何或测试计数当作性能结论。

生命周期默认保持：后台被控端运行；控制台负责控制端会话；独立操控窗口关闭只结束对应会话；关闭控制台与托盘退出是不同动作。框架接入细节可调整，但未经决策记录不能改变这些用户可见语义。

已确认的视频决策（2026-12-04，D04）：先沿用现有 **Media Foundation 解码＋D3D11 呈现**。WinUI 3 迁移围绕这条原生视频管线适配宿主、尺寸同步、输入和界面叠加；不把更换视频引擎列为本阶段前提。交换链宿主方案仍需验证，详见C04。

## 阅读顺序

| 文档 | 用途 |
|---|---|
| [01-visual-system.md](01-visual-system.md) | 主题、尺寸、布局、组件状态、样式优先级 |
| [02-console-and-devices.md](02-console-and-devices.md) | 控制台、连接、邀请、本机、设备、配对管理 |
| [03-settings-and-server.md](03-settings-and-server.md) | 设置、服务器、更新、自定义画质、确认对话框 |
| [04-session-and-control-center.md](04-session-and-control-center.md) | 操控窗口、显示器、各级控制中心菜单、覆盖层 |
| [05-input-media-and-files.md](05-input-media-and-files.md) | 输入焦点、鼠标、缩放、声音、剪贴板、文件、手柄 |
| [06-terminal-and-lifecycle.md](06-terminal-and-lifecycle.md) | 终端、窗口所有权、关闭/退出、托盘、安装界面 |
| [07-conflicts-and-decisions.md](07-conflicts-and-decisions.md) | 逐项冲突、方案、代价、建议和待选择项 |
| [08-acceptance-and-migration.md](08-acceptance-and-migration.md) | 界面覆盖清单、验收场景、分阶段迁移、证据要求 |
| [09-implementation-handoff.md](09-implementation-handoff.md) | 新会话实施入口、首轮任务、自主查阅、注意点和进度 |
| [10-m0-m1-validation.md](10-m0-m1-validation.md) | M0/M1首轮实现、真实视频原型、环境/验证结果及剩余范围 |
| [11-client-candidate-and-regressions.md](11-client-candidate-and-regressions.md) | 当前可运行候选、C09阶段例外、核心/输入/终端/设备恢复与剩余缺口 |
| [12-ui-restoration.md](12-ui-restoration.md) | 本轮工作台/操控顶栏/终端工具栏还原、截图与设备保存回归 |
| [13-source-testing-and-completion.md](13-source-testing-and-completion.md) | 本轮源码启动、测试防护、自定义画质与剩余验收边界 |
| [14-tauri-parity-and-ux-audit.md](14-tauri-parity-and-ux-audit.md) | Tauri功能对照、本地显示/文件/工具/防窥补全、UI/UX审查及验证矩阵 |
| [15-presence-pairing-and-pointer.md](15-presence-pairing-and-pointer.md) | 在线/快照、配对控制端与撤销、相对鼠标/光标/触摸接入，C24协议边界与本轮验证 |
| [baseline.json](baseline.json) | 源码摘要、界面组件清单、词条索引、现有测试索引 |

## 证据和决策的用词

- **现状**：已从当前源码确认；相关源码文件必须保留可追溯引用。
- **待实机核验**：源码不能证明的外观、可达性、性能或系统行为，不能标为通过。
- **迁移要求**：为达到用户已说明的 Windows 原生界面、其他端不变、性能优先而应满足的行为契约。
- **建议适配**：建议的 WinUI 3 实现方向，还没有用本项目做可运行验证。
- **待选择**：存在功能或体验差异，需要在冲突清单中逐项取舍；不据此删除功能。

优先级：P0 = 生命周期/数据/输入正确性/真实视频接入；P1 = 主要功能与交互；P2 = 视觉微调与低频入口。优先级不代表可以不迁移。

## 平台与范围

| 内容 | Windows 目标 | 其他平台 |
|---|---|---|
| 所有日常可见界面 | C# + WinUI 3；包含远程终端界面 | 保持原实现 |
| 会话、加密、协议、设备信任、重连 | 复用并解耦 Rust 核心 | 兼容原接口和协议 |
| 视频解码与呈现 | 已确认先保留现有 Media Foundation＋D3D11，适配新界面宿主 | 不改变现有后端 |
| 音频、输入、系统能力 | 保留合适的原生能力，逐项接替浏览器依赖并新增桥接 | 不改变现有后端 |
| 服务、托盘、驱动、更新、安装 | 保持语义，适配 Windows 发布链路 | 保持原发布链路 |
| WebView2 | Windows 最终目标不依赖；终端若临时保留须明确登记 | 不要求移除 |

Windows 当前启用 `nativeSessions` 与 `independentSessions`，不能把公共前端里存在的标签栏、总览或浏览器特有限制全部当成 Windows 当前入口。旧 usage 文档与现代码不一致时，以当前代码和后续实机核验为准。

## 文案、图标与数据

- 正式文案以 `client/src/locales/zh.ts`、`en.ts` 的 key 为身份；迁移到资源字典时保持 key、参数名及条件含义。
- `baseline.json` 收录的是开发仓库词条定义，不是用户配置，不记录控制码、密钥、真实设备或服务器运行数据。
- 图标以 `Icons.tsx`、`Logo.tsx`、安装图标为参考，可移植路径或替换为语义相同的矢量图；不把某个字体图标当成功能本身。
- 本文中的六位示例号码只描述格式，不代表真实设备。
- 不在这一阶段重命名配置字段、生成新身份或改变已有配对关系。

## 后续协作方式

按已确认边界自主实施和验证；真正涉及功能、生命周期、数据或部署的取舍才按C编号提出具体选项。每个实现条目同时关联界面编号、冲突编号、验收编号和实测证据。允许在保留功能语义的基础上改善跟手性、焦点衔接和系统集成；不还原已识别的延迟、不可达入口和布局缺陷。

检查文档与基线：在仓库根目录执行 `node docs/windows-winui3/scripts/check-spec.mjs`。该检查只证明链接、覆盖记录和历史源码摘要一致，不证明界面或功能已经实现。当前8项有意源漂移保留历史hash，解释与回归见11及12。
