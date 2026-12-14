# Changelog

本文件记录 **Shima**（基于开源项目 [fttawa/IslandX](https://github.com/fttawa/IslandX) MIT 版本演进）的主要新增能力、界面迭代与工程改进。

## Unreleased

- 全面提升全岛低帧率区域至 **120fps+** 原生高刷（已达 120fps 的页面与动画保持原样）：将频谱律动档位 `PulseTargetFps` 由 `36fps` 提至 `120fps` 并移除 `27ms` 频谱节流，为 `SpectrumBars` 新增零堆分配 120fps 指数插值（上升利落、回落丝滑，静音归位即停 0% CPU）且将 `AudioPulse` 有声采集轮询由 `10ms` 收紧至 `5ms`；移除全岛弹簧动画后半段 `slowTail` 半帧率腰斩、修正 `180Hz` 等高刷屏分频取整防跌落至 `90fps`；将 AGY 运行任务浮层进度扫光纳入 120fps 高刷档位，并细化玫瑰彩窗进度更新阈值（`0.0002 → 0.00004`）以消除超长间奏丢帧。
- 大幅优化开机启动与点击唤出流畅度：将开始菜单快捷方式迁移、最近播放与中转站 DPAPI 磁盘解密、AirPods BLE、CoreAudio 设备枚举、隐私注册表扫描及节电对账全部卸载到后台线程，并按 DispatcherPriority.Background 分片让帧挂载；常规启动与开机问候新增顶部微胶囊流体舒展入场动画，渲染循环首帧与大跨度 dt 夹紧防跳帧，歌词特效（玫瑰窗/回声/圣殿光棱）接入满帧档位；单实例唤醒异步高优派发立刻 ACK，设置窗口消除重复同步并延后至首帧渲染后平滑入场，托盘弹层保活延长至 10 分钟。
- 修复 Windows 11 24H2/25H2 电量跌至自动阈值（如 10%）触发系统自动开启节能模式后，在灵动岛电量卡点击省电按钮无法关闭的问题：补齐 `WNF_PO_ENERGY_SAVER_OVERRIDE` / `WNF_PO_ENERGY_SAVER_STATE` 的 `0`（ForceOff 强制关闭）/ `1`（ForceOn）/ `2`（Auto）三态读写支持，在电池且电量 ≤ 自动阈值点关闭时发送 `0` 压制自动省电（并带读回未确认自动补发兜底），强关态再次开启时优先发送 `2` 恢复自动规则以便插电自动退出。

- 新增 **Alan Walker 手绘 AW 开场动效（AW-2 · 极简墨迹）**（`AlanWalkerIntroView`）：切入并起播 Alan Walker 曲目时，灵动岛舒展至 `212 × 58` 画布，以与欢迎页同源的极简纯白/炭墨钢笔质感按真实停顿节拍手绘交叠 `A`、`W` 与外围未闭合呼吸细圆弧，随后温润淡出并无缝交接至歌名胶囊与后续 V7-A 首句重组（每首新切歌仅播一次、暂停续播或切页回看不打扰，支持深浅岛面连续适配、展开即刻让位与系统减少动画跳过）。
- 新增 **V7-A 字母磁吸重组**（`KineticTitleLyricView`）标题→首句歌词过渡动效：由歌名切入第一句歌词时，优先将相同字符沿抛物线直飞落位；遇中/英/日跨语种或重合字符不足 3 枚时，自动挑选 3–5 枚均匀分布领航字在弧顶 3D 翻面并伴随四芒微星变身落位，其余空位按左到右弹性补齐，完播即刻无缝交接并归零 CPU（支持深浅岛面与系统减少动画降级）。
- 修复长间奏玫瑰彩窗偶发不触发问题：`ParseYrc` 剔除网易云句尾超长空白占位词（如 14.5s 静默空格）、`ParseTtml` 按最后一个非空白词尾计算真实人声结束时刻，并为无显式空行的纯 LRC / LRCLIB 超长间奏（≥ 18s）补齐兜底识别。

- 修复长歌词滚动态下 `×N` 重复回声动效的兼容问题：计数递增（`×2→×3…`）时角标保持满不透明并以弹性脉冲+微光反馈不再闪灭；回声层共享主层徽章预留裁切边界并与主层滚动相位逐帧锁死、滚动态改用克制竖向呼吸回声不再压入角标区；锁定同位数角标最小宽度消除跳动，并修复双行同滚时边缘羽化遮罩每帧重建问题。

- 取消启动时自动弹出 AirPods 耳机电量卡片：启动发现窗口内已连接的耳机仅静默同步电量与型号（仍可在电量卡内查看与触发入耳检测），仅在运行期真正开盖或新连接时弹出。
- 歌词解析自动过滤 `[Verse 2]`、`[Pre-Chorus]`、`[Chorus]`、`[Bridge]`、`[Outro]` 等社区词库段落结构标记（保留正常括号伴唱），并优化 B1 玫瑰窗退场交接：进入玫瑰窗后幕后清空旧词、间奏结束前 280ms 提前利落淡出玫瑰窗并与文本槽严格错峰，杜绝淡出期闪回上一句或窗字重影。
- 纯音乐曲目新增「圣殿光棱 / 琉璃圣光」（EN-3 / ZH-3）专属胶囊样式与标题过渡动画：歌名驻留 1.5 秒后柔和退场，鎏金光轴自中点向两侧延展并点亮两端四角星芒、封面金晕与温润琉璃扫光，英文显示宽字距 `I N S T R U M E N T A L`、中文显示衬线「纯音乐 · 请欣赏」（深浅双主题与减少动画自适应，暂停/隐藏零空闲占用）。
- 新增 B1「玫瑰之心」间奏与 R1「回声」重复歌词动效：已知间奏 ≥ 10 秒时灵动岛收圆呈现十二瓣玫瑰彩窗与双翼星光（随播放进度 60fps 平滑点亮、开唱前 230ms 预展开，短间隔保留上一句不闪歌名、前奏/尾奏回归歌名）；连续重复歌词原句原地停留，下层扩散虚影回声并在句尾弹出 `×N` 弹性角标，切歌、暂停与拖动进度无缝衔接零残留。
- 修复播放页与歌词链路多项稳定性及交互问题：同应用多会话按播放态优先；切歌保留旧缩略图哈希基线防止旧封面误采信并支持同专辑追查兜底；跨应用切换清理残留元数据；纯时长变化解耦防误切歌与 10 秒分桶缓存防重搜；未知/占位标题跳过搜词、空艺人拒绝子串误配；切歌取消在途搜词且网易云 `-460` 升级为主机级冷却（不阻塞 LRCLIB）；中途接入超过 5 秒的时间轴按曲目窗口准确外推；`yrc` 缺 `ytlrc` 时经 `lrc`+`tlyric` MAD 锚点对齐译文；乐观跳转先于异步请求防进度条弹回、时间轴读取与偏移调节卸载出 UI 线程；以及隐藏长歌词停满帧、拖进度补艺人不取消、收起跳过进度轮询、播控按钮按下/松手配对、右侧宽横幅同步收缩歌词槽、切歌横幅标题+艺人双匹配、最近播放按曲目身份跟踪选中项、明暗渐变中点连续插值。
- 新增多源单主时间轴歌词管线：网易云曲目支持按歌曲 ID 优先匹配社区 CC0 精校逐字词库 **AMLL TTML DB**（未命中自动回落网易云 YRC / LRC），非网易云播放器与兜底路径支持时长校核（±3s）的 **LRCLIB** 开源词库，并在外语歌场景通过 MAD 锚点漂移守卫安全补全网易云译文；设置页「音乐与歌词」卡片新增当前生效歌词源实时状态行与 AMLL / LRCLIB 独立开关（关闭歌词总开关时零网络请求）。
- 歌词优先使用网易云逐字时间戳（`yrc` / `ytlrc`）并在间奏与尾奏自动清屏，缺失时无缝回落常规 `lrc` / `tlyric`；同时恢复独立 110ms 换句动画前瞻并启用精准行边界唤醒，减少卡拍与重复 IPC 抖动。
- 新增常见蓝牙耳机（AirPods / Beats / Sony / Bose / Galaxy Buds / Sennheiser 等，支持经 Windows 蓝牙 VID/PID 识别改名后的 AirPods）、2.4GHz 无线耳麦、蓝牙免提与有线/内置输出的自动音频延迟校准；设置页「音乐与歌词」卡片新增「自适应耳机延迟」开关与耳机偏移一键「归零」按钮，实时展示当前输出设备、型号匹配状态与自动补偿毫秒数（关闭后回落手动滑块控制），耳机偏移滑块改为围绕 `0 ms` 个人微调并自动平滑迁移旧版配置。
- 新连入非 Hands-Free 耳机（AirPods、蓝牙耳机、USB 耳麦或 3.5mm 耳机）且当前默认输出为外放时，自动将系统默认音频输出切到新耳机；手动切回外放时保留选择不反抢。

## v1.3.2 — 2026-12-12

- 恢复灵动岛深浅主题切换时较柔和的渐变。切换窗口后仍会快速判断背景明暗，颜色确定后再平滑过渡。开启系统减少动画时继续采用快速切换。
- 隔离本地自检使用的岛体和上下文预览窗口，避免开发期间的模拟卡片盖住正在使用的桌面。

<!-- notesEn: Restored the gentler transition between light and dark island surfaces while keeping fast background detection and reduced-motion support. Developer self-tests now keep sample island and context preview windows off the visible desktop. -->

## v1.3.1 — 2026-12-12

展开时钟即可查看秒数、本地日期、UTC 偏移与时区城市。Shima 使用 Windows 的时区设置，无需定位。音乐与歌词页现在可以分别调节扬声器和耳机的歌词偏移，切换输出设备时自动切换。

### 桌面交互

- 设置页切换时直接合成前后两页，标题、导航与内容分层滑动。滚轮滚动采用平滑位移，主页预览可切换官网同款昼夜景色。支持系统减少动画选项。

- 音量控件从电池卡移到音乐卡。点击喇叭切换静音，拖动滑条或滚动鼠标调节系统音量，旁边显示百分比。仍可切换输出设备。
- 更新为落日海湾图标。开始菜单将指向当前程序的旧版 IslandX 快捷方式迁移为 Shima，并统一 Windows 应用标识。

- 时钟支持夏令时以及半小时、45 分钟偏移。修复小幅回拨后重复报时的问题。
- 拖动进度条时切歌会取消这次跳转。改进同名歌曲的歌词、译文、封面和播放历史匹配。
- AirPods 自动续播会核对原来的播放器、曲目和输出设备。耳机来源变化时重新识别佩戴状态，过期电量不再当作实时读数。
- 改进多屏全屏避让、跟随光标、隐藏时的渲染开销、读屏操作和系统减少动画支持。

### 数据与系统

- 退出 Antigravity 后停止显示运行指示和上下文浮窗，保留手动查看本地额度的入口。

- 剪贴板和文件中转站的保留时间互不影响。自动粘贴前会检查目标窗口和内容。修复历史文件被占用时覆盖旧记录的问题，清理失败可以重试。
- 设置保存失败时给出提示。新增分享副本导出，省略位置、显示器与账号信息。
- 省电阈值按原电源计划恢复。改进低电量提醒、音频输出切换、USB 插拔、网络切换和下载完成提示。
- AGY 任务浮层与上下文提醒更易查看，修复多账号提醒、隐藏与别名刷新、额度文件短暂写入不完整以及等长上下文更新的问题。
- 降雨时间和强度按当前这段雨计算。切换位置后取消旧请求，减少定位指示误报。

### 更新与官网

- 更新清单启用 Ed25519 签名校验。更新程序会等待新版完成启动，并限制网络停滞时间。
- [新版官网](https://shima.miruku.tech/) 保留昼夜过渡和灵动岛动画，支持手动切换演示、调整示例音量和查看本地时区。
- 本次提供 Windows x64 单文件程序。源码构建支持 Windows ARM64，更新程序会检查架构。

<!-- notesEn: Context pop-ups now close when Antigravity exits. Settings now use layered page transitions, smoother scrolling and an interactive day/night preview. The Windows app and Start menu use the same Shima identity. Volume controls now live in the music card. Drag the slider, use the wheel or mute the active output. Look for Shima and its new sunset icon in the Start menu. The expanded clock now shows seconds, date, UTC offset and the local time zone without requesting location access. Set separate lyric offsets for headphones and speakers. AirPods resume playback only in the original session. This release improves media seeking, clipboard and file retention, AGY account and context updates, multi-monitor behavior, power plan recovery and accessibility. Settings can be exported as a shareable copy. Updates verify signed manifests and wait for the new app to start. Try the live clock, music controls and day-to-night transitions on the bilingual website. This release includes a Windows x64 executable. Native ARM64 builds are available from source. -->

## v1.2.4 — 2026-12-08

新增 AGY 零插件原生上下文窗口占用与任务清单进度（首条社区 PR #4），全面优化内存占用与后台读盘功耗，重构主位权重与跳转防抖、右键工具栏收回与圆角投影，并加固本地数据安全与稳定性、系统减动效和无障碍支持。

### 新增与优化

- **AGY 零插件原生上下文窗口与任务清单进度**：特别感谢首位社区贡献者 [@the-snowpear](https://github.com/the-snowpear)（[PR #4](https://github.com/Miruku-H/Shima/pull/4) / Closes #3），新增任务浮层进度填充、悬浮 8 类上下文明细卡、触顶 ETA 预测与高水位里程碑提醒，并修复 WPF 进度条圆角裁剪与扩展卡片防打扰逻辑。
- **全面内存与功耗优化**：剪贴板图片无损 PNG 压缩与 96px 缩略图、AGY SQLite 覆盖索引/增量读取/目录缓存/WAL 防抖、环形光栅缓存与环形零分配音频缓冲、无媒体自动挂起、背景采样渐进退避及托盘弹层 30s 闲置释放（实测私有工作集 221→~75 MB、读盘降至 0.02~0.37 MB/s、UI 线程负载大幅下降）。
- **主位权重与跳转防抖重构**：音乐固定压过 AGY 主位、普通刷新不抢位、2.5s 同级冷却、手锁尊重与小球切回不冻词，修复 AGY 掉 10% 与里程碑横幅被遮挡/误吞问题。
- **右键工具栏交互与投影精修**：改用真实光标坐标检测，离开岛体与工具栏约 2 秒自动收回（0% 空闲开销），修复底部左右圆角投影裁切黑耳。

### 安全与稳定性

- **安全与持久化诚实性加固**：最近播放历史 DPAPI 加密落盘与自动迁移、本地 JSON 4 MB 读取上限、封面清理与存储统计目录联接点（ReparsePoint）防越界、临时读锁与损坏隔离、清空/保存/导入失败诚实反馈与原子回滚、最近播放后台写入代际屏障、拒绝空配置与保护部分导入未出现字段、保留跳过版本与导入热键冲突提示。
- **稳定性、系统适配与无障碍升级**：去除硬编码版本兜底、更新重拉失败自动重拉与双失败回滚旧版 + 7 天过期暂存清理、音频输出切换异步 MTA 不阻塞 UI、节电模式残留启动三态对账与一键恢复、媒体发布 `Interlocked` 重入闸门、`SafeFireAndForget` 异常诊断、单实例唤醒 ACK 握手、尊重系统减少动画（`ClientAreaAnimation`/`UIEffects`）、设置中心全页键盘导航与 `AutomationProperties` 读屏支持、Release CI 自动生成并校验 `update.json`。

<!-- notesEn: Added zero-plugin native AGY context window usage and task checklist progress (special thanks to first community contributor @the-snowpear in PR #4 / Closes #3) with task-pill fill, 8-category hover breakdown, ETA prediction, high-watermark milestones, rounded progress-bar clipping, and expanded-card non-intrusiveness fixes. Delivered broad memory and power optimizations (lossless PNG clipboard compression & 96px thumbnails, AGY SQLite covering index/incremental read/dir cache/WAL debounce, ring raster & zero-alloc audio buffers, idle media suspension, progressive backdrop sampling backoff, and 30s tray popup idle release: ~221 to ~75 MB private working set, 0.02-0.37 MB/s disk read). Reworked priority arbitration and jump debounce (music outranks AGY, regular refreshes yield, 2.5s same-priority cooldown, manual-lock respect, lyrics unfreeze on orb return, milestone visibility fixes), cursor-based right-click toolbar auto-retract (~2s, 0% idle) & bottom corner shadow clipping fixes, DPAPI-encrypted recent media history with 4 MB JSON caps, ReparsePoint traversal guards, atomic rollback/honest error reporting, update self-rollback & 7-day staging cleanup, async MTA audio switching, startup power-saver reconciliation, Interlocked media gates, SafeFireAndForget diagnostics, single-instance ACK handshake, system reduced-motion support, full Settings keyboard/screen-reader accessibility, and CI-verified update.json generation. -->

## v1.2.3 — 2026-12-07

新增多显示器与岛体缩放、全屏避让策略、右键工具栏自定义、音乐音源过滤与本地数据管理；同步升级设置页灵动岛同款弹簧切页动效，并将自适应黑/白岛过渡提速约 4 倍。

### 新增

- **多显示器策略与岛体缩放**：通用页新增「显示器定位」（主显示器 / 指定屏幕 / 跟随鼠标所在屏幕）与「岛体缩放」（`90%` / `100%` / `115%`），即时生效并支持多屏 DPI 独立适配。
- **全屏避让策略**：新增「自动避让 / 仅游戏避让 / 始终显示」三档全屏行为切换，兼顾观影、游戏与常驻提醒场景。
- **右键工具栏自定义**：支持在设置中自由调整右键快捷工具栏按钮的显示/隐藏与排列顺序，只保留高频入口。
- **音乐音源过滤与律动小球独立开关**：新增「忽略浏览器音源」选项避免网页音视频抢占音乐卡片，并提供「后台听歌右侧律动小球」独立开关。
- **本地数据管理与配置迁移**：新增本地数据分类占用查看、两步内联安全清空（无需弹窗打断）以及 JSON 配置文件一键导出/导入。

### 优化

- **设置页灵动岛同款弹簧切页动效**：切页升级为 `SpringValue` 物理弹簧驱动的快照交叉淡化与正反向错位滑移，配合左侧液态弹簧导航胶囊，交互质感与岛体保持一致。
- **自适应黑/白岛过渡提速约 4 倍**：重构采样与切换链路（220ms 常态采样 + 65ms 前台切窗即采 + 75ms 快速二次确认 + `780 / 55.86` 物理弹簧），跨深浅窗口切换几乎零迟滞。
- **开源协作文档完善**：补齐 `CONTRIBUTING.md` 贡献指南与 Pull Request 模板，规范本地构建、测试验证与提交检查项。

## v1.2.2 — 2026-12-07

空闲音乐页升级为上次播放播放器卡片，支持保存暂停进度、跨播放源冷启动唤醒续播及网易云关闭后精准恢复对应歌曲。

### 新增

- **空闲态上次播放播放器卡片**：未在播放音乐时，音乐页直接以与实时播放器完全一致的 `420×176` 卡片形态停留（88×88 G3 圆角封面、歌名/歌手、上次暂停进度条与时间戳、居中 `|<` / `▶` / `>|` 控件），优先定位到最近一次专用音乐播放器曲目；点击 `|<` / `>|` 可逐首翻阅历史记录，进入实时播放时零高度跳变丝滑衔接。
- **进度与歌曲 ID 本地持久化**：`RecentMediaStore` 新增暂停进度、总时长与来源歌曲 ID 持久化字段，暂停或会话断开时自动落盘当前播放位置，下次打开继续停在上次进度。
- **冷启动唤醒播放器与网易云精准续播**：播放器关闭后在岛上点击播放，Shima 会自动按本地路径、KnownFolder、商店应用 AUMID、注册表或开始菜单快捷方式拉起对应播放器，并在后台等待 Windows 媒体会话注册后自动补发续播指令；针对网易云音乐还支持通过歌曲 ID（含本机 `playingList` 只读反查）经 `orpheus://song/{id}/?autoplay=1` 冷启动并精准还原到对应歌曲。

## v1.2.1 — 2026-12-07

双源 AGY 账号去重合并、设置页账号管理与全屏/120fps 高帧率体验、自定义中转站留存时长、托盘菜单版本号与中英快切，以及命令期运行态与截屏恢复修复。

### 新增

- **设置页全屏模式与 120fps 高帧率优化**：设置窗口右上角新增全屏切换按钮（同时支持双击标题栏、`F11` 快捷键及全屏态按 `Esc` 优先退出），全屏时满幅无圆角铺陈并将内容卡片居中限宽；全局将 WPF 动画帧率提升至 120fps，配合 `ContentScroll` 120fps 弹簧平滑滚轮与 `BitmapCache` 阴影层缓存，切页与滑动丝滑流畅且空闲 0% CPU。
- **托盘右键菜单直显版本号与语言快切**：托盘菜单顶部品牌栏直接展示当前版本号（如 `v1.2.1`），并新增「语言 `EN | 中文`」暖米黄弹簧滑块，无需进入设置即可一键实时切换中英界面。
- **剪贴板与文件中转站自定义留存时长**：两组留存档位条新增「自定义 / Custom」档位，支持按小时或分钟自由输入留存时长（1 分钟 – 30 天），改动即时生效并落盘。
- **AGY 账号管理卡片与单项恢复**：设置页模块页升级为「已识别账号 (N)」暖纸卡片，直接展示当前活跃标识、配额摘要（无邮箱隐私）、短别名输入框与显眼删除按钮，已删除账号支持逐个点选恢复胶囊或一键全部恢复。

### 修复

- **双源 AGY 账号合并防丢失**：将 `agy-powertools` 原始邮箱规范为与 `shima-quota-sync` 同源的 16 位小写 SHA-256 哈希，改为双源按账号与配额桶逐项去重合并，热号取最新实时采样、未切换的历史备号完整保留，不再因切换新同步插件导致旧账号消失。
- **AGY 执行命令期间不掉运行态**：`AgyUsageReader` 改为扫描会话尾部 20 条步骤，并行工具或后台命令仍在执行（`status = 2`）即使排在较新已完成步骤之后也不再误判为空闲，杜绝执行命令时右侧提示消失、恢复思考后重复弹出横幅。
- **截屏结束不消失**：截屏冻结覆层（`ScreenClippingHost` / `SnippingTool` / `Snipaste` 等）期间不再触发岛体隐身，同时新增 `EVENT_SYSTEM_FOREGROUND` 前台事件钩子与隐藏态 200ms 快速复检，确保任意全屏退出后岛体瞬时恢复。
- **移除勿扰模式（Focus Assist）适配**：彻底移除 Windows 勿扰模式 WNF 监听与右侧勿扰轻提示横幅，保持体验纯粹克制。

## v1.2.0 — 2026-12-06

暖米黄宣纸风托盘菜单与设置中心全面重塑、后台听歌右侧音乐律动小球、剪贴板/中转站独立留存时长与 AGY 账号移出/恢复。

### 新增

- **后台听歌右侧音乐律动小球**：正在播放音乐、主岛不在音乐页（如查看 AGY 额度、时钟、天气或电池）且右侧分离槽位空闲时，自动弹出 `32×32` 独立黑/白自适应圆球，内嵌 6 频段封面主色实时 WASAPI 频谱律动条；右侧有 AGY 旋转小球、隐私点或快捷横幅时自动让位，空闲后丝滑回显；单击小球一键切回音乐主视图，暂停即自动收起保持 0% 空闲 CPU。
- **剪贴板历史与文件中转站独立留存时长**：在「设置 → 功能模块 → 剪贴板与文件中转站」新增两组暖米黄滑动档位条，支持独立配置剪贴板留存（`1h / 5h / 12h / 24h / 7 天 / 永久`）与文件中转站留存（`1h / 5h / 12h / 24h / 退出清空`），修改立即生效并在启动加载前应用；退出时若设为「退出清空」自动清理文件板。
- **AGY 账号移出与一键恢复**：在「设置 → 功能模块 → AGY 额度监控」中每个账号短别名旁新增移出按钮，仅在本地以不可逆盐哈希记录隐藏名单（绝不触碰外部插件文件、绝不存邮箱），移出后实时从岛体切换栏与通知中过滤并在移除当前活跃号时自动补位；底部提供「已移出 N 个账号 · 全部恢复」随时一键还原。
- **暖米黄宣纸风托盘菜单与设置中心全面重塑**：`TrayMenuWindow` 与 `SettingsWindow` 全 6 页升级为官网同款常驻暖米黄宣纸色系（`#F6F4EC / #FAF9F5 / #EFECE2 / #141413`）与衬线标题、等宽微标，带来顶部微呼吸迷你岛品牌微卡、弹簧浮白外观滑块、左侧弹簧滑动导航卡片、错峰卡片浮入与通用页实时互动迷你岛预览舞台。

### 修复与工程

- **测试与探针配置零污染护栏**：`AppConfig` 新增 `BlockDefaultPathWritesForTests` 护栏与 `PersistencePathOverride` 路径覆写，`WeatherProbe` 与 `AirPodsProbe` 全局开启防写保护并校验真实 `%APPDATA%\IslandX\config.json` 全程零触碰，彻底杜绝自检覆盖用户本地配置（如重置 `LyricsEnabled`）。
- **首次使用隐私说明强化**：中英 README 首段正下方及官网音乐、隐私与下载区均补充「歌词与天气默认关闭及开启路径」显眼提示。

## v1.1.1 — 2026-12-06

升级欢迎手写动画、免限流更新回落链与官网实时版本同步。

### 新增

- **升级后首启手写「Welcome to vX.Y.Z」动画**：通过应用内自更新重启或手动升级至新版本后，灵动岛启动时自动以流体手写体逐笔写出 `Welcome to vX.Y.Z`（适配任意版本号与深/浅双主题），播完自动回弹并保持 0% 空闲 CPU。
- **官网一键部署脚本**：新增 `tools/deploy-site.ps1`，发版后自动将 `site/` 与最新 `update.json` 部署到 `shima.miruku.tech`。

### 修复

- **免限流更新清单回落链**：`UpdateService` 依次尝试 `shima.miruku.tech/update.json`、`releases/latest/download/update.json` 与 `raw.githubusercontent.com/.../site/update.json`，彻底规避未认证 GitHub API 60 次/小时 403 限流及站点未部署时的 HTML 响应报错。
- **官网下载链接与版本日期实时同步**：`site/index.html` 改为每次加载实时校验 `./update.json`（含免限流回落），同步更新版本号、发布日期与下载按钮地址，确保访客始终下载最新版本。

## v1.1.0 — 2026-12-06

应用内零依赖自动更新、启动手写「发现更新」动画与独立额度同步插件支持。

### 新增

- **零依赖应用内自动更新**：优先匿名读取静态版本清单（`shima.miruku.tech/update.json`），失败自动回落 GitHub Releases API；严格校验受信任 HTTPS 域名与 64 位 SHA-256；优先下载 Brotli 压缩包（`Shima.exe.br`）加速传输并回落原始 `Shima.exe`；通过零脚本自替换（`--apply-update` / `--cleanup-update`）实现原子替换、最多 3 份备份轮转与校验失败自动回滚；默认启动自动检查（零遥测），可在设置关于页随时关闭或手动检查。
- **启动手写「发现更新 / Update Available」动画**：与首次启动 `Hello` 风格一致的中英双语矢量手写动画，点击即可直达关于页查看更新日志并一键更新；新增设置关于页更新卡片、更新动画预览与托盘更新入口。

### 改进

- **独立额度同步与 100% 满额池支持**：`AgyQuotaProvider` 同时监听 `shima-quota-sync`（主目录）与 `agy-powertools`（回落目录），按采样时间择优并同刻优先 `shima-quota-sync`；支持未消耗 100% 额度池（`resetTimeMs: null`）与 5h 回满提示；同步工具入口指向独立开源组件 [Miruku-H/shima-quota-sync](https://github.com/Miruku-H/shima-quota-sync)。
- **发布流水线与官网同步**：发布工作流自动产出 `Shima.exe.br`、双产物 `SHA256SUMS.txt` 与 `update.json` 并同步官网清单；新增 `tools/release.ps1` 版本校验脚本；官网与说明文档同步更新隐私说明。

## v1.0.2 — 2026-12-05

第二轮审查修复版本，主要修正真实功能缺陷。

### 修复

- **剪贴板历史**：按类型分别限额（文字 / 文件 30 条、图片 10 条），截图不再冲掉文字历史；时间戳改用 UTC，重启后保持原顺序。
- **全屏避让**：无边框 / 浏览器全屏（QUNS_BUSY）及铺满显示器的前台窗口也会避让，不再盖住视频和游戏。
- **点击穿透**：非活动感应区完全透明，不再吞掉附近其他程序的点击。
- **启动容错**：启动第二阶段出错时仍保证托盘可用或报错退出，不会无法退出。
- **文件中转站**：关闭后不再接收拖放。
- **天气**：预警按北京时间正确判断时效（海外电脑不再丢预警）；降雨图高亮不再提前一格；自动定位结果立即保存。
- **歌词**：接口返回非 JSON 时退避重试，不再永久缓存为"无歌词"；保留 LRC 空时间戳，间奏 / 尾奏不再停在上一句；偏移滑块防抖。
- **开机自启**：识别并修复任务管理器中的"已禁用"状态。
- **省电**：原电量阈值持久化，重启后关闭不再写错。
- **AGY 用量**：SQLite 忙 / 半读结果不再被缓存。
- **热键**：拒绝仅带 Shift 的组合键。
- **提示**：静音等侧边提示在所有形态下可见。
- **切歌**：快速切歌不再闪旧快照；最近播放封面改为后台解码。
- **设置窗**：按所在显示器限制尺寸；Alt+F4 关闭前先提交未保存的输入。
- **AirPods**：左右耳图标对调修正。

### 工程

- `pack.ps1 -Output` 增加删除保护（拒绝盘符根、仓库根及上级、用户目录）；仅 `-Deploy` 时才结束正在运行的进程。
- 发布工作流：产物统一命名为 `Shima.exe`；CHANGELOG 小节为空时回退默认文案。

## v1.0.1 — 2026-12-04

以稳定性、隐私与发布可信度为主的修复版本。

### 隐私

- **剪贴板历史隐私**：跳过密码管理器标记为敏感 / 不入历史的剪贴板内容；落盘的剪贴板文本改用 DPAPI（当前用户）加密保存；功能可在设置中关闭。
- **定位隐私**：上报 Nominatim 反查前将坐标四舍五入降精度，并携带规范的 User-Agent。

### 配置与数据可靠性

- **配置不再被覆盖**：配置文件被占用 / 读取失败时不再用默认值覆盖原文件；枚举字段宽松解析（未知值回落默认而非整份作废）；设置变更防抖合并保存；原子写入改为落盘刷写（flush to disk）后替换，断电不丢配置。
- **文件中转站安全删除**：清理暂存副本前校验路径位于中转站目录内，杜绝误删外部文件。

### 线程安全

- AGY 账号别名改为快照读取；修复调度器卡片关闭（dismiss）竞态；单实例退出时的关闭顺序修正；UI 线程可恢复异常不再直接终止进程。

### 媒体链路

- 修复刷新丢失、WinRT 调用超时挂死、事件处理器重复注册；歌词请求失败指数退避；封面图下载限制主机与体积；拒绝从 UNC 路径启动播放器 / 打开文件。

### AirPods

- BLE 监听异常后自动恢复；改用被动扫描（不主动发送扫描请求），降低功耗与射频占用。

### 功耗

- AudioPulse 无声时自动空闲；隐私指示点轮询降频；AGY 探测改为按需进行。

### 渲染

- 跑马灯改由主渲染循环驱动；加载转圈（spinner）修正；几何对象冻结（Freeze）减少分配；频谱绘制修正；托盘图标按 DPI 生成清晰尺寸。

### 工程化

- CI 加固：最小权限、同分支并发取消、Actions 固定到提交 SHA、SDK 由 `global.json` 锁定；新增 `Directory.Build.props`（确定性构建）。
- 新增标签触发的发布工作流：构建前跑全部自检，产出单文件 `Shima.exe`、`SHA256SUMS.txt`，并附带 GitHub 构建来源证明（build provenance attestation）。
- `WeatherProbe` 自检改为跑完全部套件再汇总，任一失败即返回非零退出码。
- `tools/patch-agy-powertools-quota.mjs`：备份与原文件哈希绑定，恢复前校验；20 秒强制轮询改为 `--force-poll` 显式开启。
- 官网改用系统字体栈，不再请求 Google Fonts。

## v1.0.0 — 公开版演进总览

### 外观与流体体验

- **自适应深 / 浅双主题**：支持「自动 / 深色 / 浅色」三段外观；自动模式实时采样顶部屏幕明暗，浅底呈现深黑胶囊、深底自动切换柔白浅色岛。
- **首次启动双语手写动画**：原创矢量手写 **hello → 你好 → Shima** 品牌定帧动画，后续仅在开机自启时轻声问候。
- **高帧率与低空闲功耗**：原生支持高刷流体弹簧形变，静止后自动摘除渲染循环保持极低空闲占用；修复惯性滚动掉帧与高卡片收起尾帧闪烁。
- **全应用实时双语（English / 简体中文）**：设置中心、自绘 G3 托盘菜单、右键工具栏、主岛卡片及各 Provider 均支持运行时即时切换，无需重启。

### 硬件与系统感知

- **AirPods / Beats 原生 BLE 接入**：基于 WinRT BLE 广播解析开盖弹窗、左耳 / 右耳 / 充电盒三栏电量与连接提示（零第三方驱动）；内置已连接型号过滤与同型号临近设备冲突自动撤防机制。
- **原创 24×24 硬件轮廓矢量图标库**：手绘原创 24×24 矢量贝塞尔路径覆盖全系列 16 款 AirPods / Beats 型号（10 大轮廓族），支持外部 `airpods_icons.json` 热加载覆盖。
- **入耳检测自动暂停与恢复**：解析佩戴状态并在摘下时暂停媒体、60 秒内重戴自动恢复，具备防抖与本机已连接守卫。
- **独立分体式硬件隐私指示点**：摄像头（绿）、麦克风（橙）、定位（蓝）独立分体气泡，监听系统隐私注册表状态并支持短时防闪烁保持。
- **一键省电模式**：Win11 零轮询电池/节能状态监听与电源卡片一键开关。
- **右侧事件驱动轻提示**：覆盖大小写/麦克风静音、屏幕亮度、浏览器下载完成定位、省电与勿扰状态、网络断连/受限/重连与切换、U 盘插拔与安全弹出、音频输出设备一键切换。

### 媒体与逐句歌词

- **系统媒体与最近播放**：多会话同源择优接管、悬停进度条精准 Seek、无播放时展示最近播放历史快速唤起、暂停静默平滑回落至时钟。
- **逐句歌词与译文（默认关闭，需手动开启）**：无缝单向循环跑马灯与动态边缘羽化遮罩、LRC 偏移与元信息过滤、IPv4 优先双栈快速请求与封面超时解耦。

### 效率工具

- **剪贴板历史卡片**：岛内自适应展开卡片，支持左键回填至原窗口、右键复制、图片去重、拖出使用与惯性滚动。
- **临时文件中转站（File Shelf）**：拖入暂存、拖出投放至其他应用、5 小时 TTL 自动清理暂存副本与二次确认一键清空。

### Antigravity（AGY）额度与本地活动监控

- **100% 本地只读解析**：支持纯本体零插件本地活动监控（实时活跃会话数与 7 天用量统计），并在安装外部同步数据时展示双池 5h / 7d 额度、倒计时与多账号短别名切换；邮箱字段不展示、不落日志。
- **流畅刷新与状态联动**：基于视觉指纹差分与柔和快照淡入更新，活跃会话自动切入、停机自动回落时钟，并支持紧凑悬浮任务浮层。

### 可靠性与工程化

- **单实例跨进程唤醒**：二次启动自动置顶展开现有实例，支持异常退出后互斥锁恢复。
- **配置与诊断保障**：原子化配置持久化（损坏自动备份恢复）、本地崩溃日志轮转（`%APPDATA%\IslandX\`）、独立天气灾害预警持久化去重。
- **单文件打包与自检体系**：`tools/pack.ps1` 支持自包含单文件打包、SHA-256 校验与 `-Deploy` 历史备份自动轮转（默认保留 3 份）；内置 `WeatherProbe` 与 `AirPodsProbe` 离线确定性自动化自检套件。
