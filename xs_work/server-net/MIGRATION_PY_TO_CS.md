# 本地网关语言迁移记录

本文件记录 C# / .NET 10 的现行入口、兼容契约与已执行证据。项目供本机单客户端离线研究；监听回环地址，通过 adb reverse 和设备 DNAT 连接。整体迁移进行中，阶段 6.5 和阶段 7 尚待验收。

## 入口与数据

在 PowerShell 中从 `D:\Cedrus deodara\xs_work\server-net` 执行：

```powershell
.\build.ps1
.\run.ps1 --help
```

build.ps1 发布至 dist，使用已安装的 SDK 10.0.100 和 .NET 10 运行时；清空 NuGet 源，零 PackageReference。既有构建证据使用空包缓存和无效网络代理，不声称切断了宿主机所有网络。

run.ps1 固定进程工作目录为 server-net。默认数据目录 `../server`、捕获目录 `../capture`、日志 `srvnet.log`。直接运行 dist 内的 exe 也必须采用该工作目录，或显式传绝对目录。原存档、邮件、卡池与热配置继续共用，不复制到发布目录；隔离测试才复制数据。

| 文件 | 读取/写入规则 |
|---|---|
| savestate.json | 启动加载、播种或迁移；业务事件后保存；修改前停服并备份 |
| mails.json | 请求列表、打开/领取时读取；打开和领取会重写；缩进 2 |
| gacha.json | 启动加载 47 池配置；更改后重启 |
| battle_mids.txt | 每次结算热读；缺失/空配置回退 CLI 区间 |
| raffle_variant.txt | 动员/记录请求热读；实验变量按原实现保留 |
| frames_login.txt | S→C 标记与下一行 hex 的双行回放格式，启动加载 |
| level_ids.txt | 历史回放关卡清单。正常模式使用 `StageData` 的真实关卡 ID，历史清单用于识别旧存档误写的任务 ID。 |
| sbox_init.json | 256 项握手 S-box，启动读取 |

仓库中的模拟器联调入口为 `server-net/start.bat` 和 `scripts/start_private_server.ps1`。启动脚本会检查模拟器在线状态、ADB 转发和设备端重定向，再启动本地网关。若模拟器的 ADB 安装在其他目录，可用 PowerShell 参数 `-AdbPath` 指定。`-NoApp` 跳过启动游戏，`-Announce` 保留旧调用兼容，邮件内容由 `mails.json` 管理。停止入口为 `scripts/stop_private_server.ps1`，按 32011 监听进程停止网关并检查设备端转发清理结果。

## 冻结基线与映射

基线标识为 `xs_work/backup/pre-migration-20261111_174249`，manifest.csv 保存原文件 SHA-256。没有 git commit 可引用。核心 oracle 源码不修改；G5 真实客户端可按协议正常写运行数据，文档与源码完整性应分开核对。

| 原参考实现 | 当前实现（相对于 server-net） |
|---|---|
| server/srv26.py | src/NldServer/Program.cs、Sessions/SessionHandler.cs、LevelSettler.cs、FramePatcher.cs、ReplayFrames.cs |
| server/state.py | Domain/PlayerState.cs、Proto/Wire.cs、Messages.cs、Json/PyJson.cs、OrderedMap.cs |
| server/raffle.py | Domain/GachaEngine.cs、Random/GachaRoller.cs、Random/PythonRandom.cs、Domain/Consts.cs |
| server/mail.py | Domain/MailStore.cs、Proto/Messages.cs |
| server/cli_test.py | tools/NldCli/ProtocolClient.cs、Scenarios.cs、Program.cs |
| RC4 / Session | Net/Rc4.cs、FrameCodec.cs、SessionWriter.cs、GatewayServer.cs |

### Non-goals

- srv2.py 至 srv25.py 等旧版本只供追溯；gateway.py、hs_probe.py、crack_key.py、pb.py、frames.py、msgid_enum.py 是历史 MVP/研究工具，不替换为现行服务。
- tools、capture/tools、patch 下的研究脚本，以及 xs_repack/deploy.sh 的打包工具链不属于服务端迁移范围。
- 不修改客户端 payload、tramp 或安装包，不实现官方 DLL headless 帧同步主机、联机、运营、支付，也不生成 341 个 NLDPB 消息类型。
- 历史提示词/台账中的旧文件名表示当时版本；保留原证据，不能将当年的 PASS 改标成 C# 验证。

## 28 个参数

| 参数 | 默认 | 说明 |
|---|---|---|
| --port | 32011 | 监听回环端口 |
| --hold | 1200 | 运行秒数，到期自然退出 |
| --state-from | 2 | 跳过回放前两帧 |
| --replay | capture-dir/frames_login.txt | 可覆盖回放源 |
| --variant | 3 | 进关应答链变体 |
| --node0 | 300001 | 初始节点 |
| --no-patch18 | false | 关闭登录帧改写，保留历史参数名称 |
| --avatar-mode | op | op / op+base / echo |
| --exit-mode | op,level | 可包含 echo |
| --battle-mids | 空 | 结算 BattleResult 区间回退值 |
| --battle-result | 1 | 为兼容既有脚本保留，当前不影响行为（no-op） |
| --guide | 0 | 显式引导覆盖；正常推进不用该参数 |
| --task-state | 0 | 任务状态覆盖 |
| --actor-level | 0 | 角色等级覆盖 |
| --avatar | 0 | 形象覆盖 |
| --unlock | 0 | 标记 passed，不自动给三星 |
| --unlock-star | 0 | 显式三星解锁开关 |
| --reset-stars | 0 | 清星，保留 passed |
| --extra-levels | 空 | 额外 id / 区间 |
| --mail-mode | 1 | 自定义邮件开关 |
| --level-chapters | 0 | 扩展章节数 |
| --level-per-chapter | 15 | 每章关数 |
| --raffle-mode | 1 | 动员接管 |
| --save | 1 | 持久化状态模式 |
| --data-dir | ../server | 共用数据目录 |
| --capture-dir | ../capture | 捕获与 S-box 目录 |
| --log | srvnet.log | 日志路径 |
| --rng-seed | null | 仅测试使用固定种子 |

## 必须保持的契约

18 个上行分支为 `1,3,6,14,17,19,20,22,32,34,37,38,55,59,63,151,140,176`（1 是握手）。未知的非心跳消息保留通用 OpResult 回退。
`ImplementedMids` 保持这 18 项**冻结不变**；任务/战令/名片一族
（`40,91,93,136,142,146,159,160,179,181,182,184,195,197`）全部登记在 `ExtendedMids`，
只在 `--save 1` 下生效，不参与 oracle 等价断言。

C→S 帧是明文长度加 RC4(mid、seq、protobuf)，S→C 全程明文。mid=2 回 10 01；握手后 KSA 输入为 8 字节小端整数 1。进关 variant 3 保留七帧链。帧长非正或超过 65535 即断连。心跳保存完整 64 位毫秒。

mid=20 与 mid=151 使用同一个 LevelSettler。撤退只回复已有记录。正常模式下，冻结兜底需要当前普通关已上报成功任务，因为教程暂停时也会连续收到相同快照。满足条件后，第三次重复触发 `[1,0,0]` 兜底结算。`--tutorial-reward 0` 保留历史回放规则。

mid=59 保留双引导槽和 sub+1 持久化，mid=17 忽略无效 UTF-8 并回 mid=10+11；其他指定入口使用替换式 UTF-8。角色升级回全量 mid=13；领邮件补发 mid=12、33。扫荡校验 79/80，星级逐颗 max 合并。47 池保底、同组继承、特别任命校验、POINT 与重复折算保持 oracle 结果。

JSON 采用保序映射，1 空格缩进、中文原样、无尾换行；Windows 文件使用 CRLF，邮件缩进 2。随机数对齐 CPython MT19937 与 choices；状态访问/保存经全局 SemaphoreSlim，日志写失败吞异常。

## 任务系统（每日 / 每周 / 军旅成就 / 战令）

### 配置来源

`src/NldServer/Domain/TaskData.cs` 由 `tools/carve_luban.py` + `tools/gen_taskdata.py` 从客户端**内存堆明文 Luban JSON** 生成。
磁盘上的 YooAsset 配置包是加密的（首 32 字节为固定密文头），但运行时客户端把解密的 JSON 留在托管堆里，
`capture/hit_1.bin` 就是一份完整快照。提取采用「锚定 `"ID"` + 正则逐字段」的容错方式：
堆里记录之间有 GC 空洞，整对象 JSON 解析与括号匹配都会在空洞处断掉。

| 表 | 条数 | 用途 |
|---|---:|---|
| `actorcfg_taskmain` | 544 | 任务定义（FunctionType 1/2/3/4/5/7/9/10/11/12） |
| `actorcfg_taskcount` | 274 | 计数定义（EventType + 三级筛选参数） |
| `item_rawreward`（任务奖励组） | 3491 | `RewardID` → 道具 |
| `actorcfg_taskactivity` | 10 | 每日 4 档（25/50/75/100）、每周 6 档（25/50/75/100/150/200） |
| `actorcfg_energypointpurchase` | 5 | 钻石购体阶梯 20/40/60/100/150，每次 +50 |
| `actorcfg_medalconfig` | 29 | 勋章 → 道具 / 来源任务 |
| `battlepasscfg_battlepassconfig` | 5 | 赛季 40001..40005，`WeekExpMax=1600`、`MaxLevel=70` |
| `battlepasscfg_battlepassrewards` | 350 | 5 赛季 × 70 级普通/高级奖励 |
| `charactercfg_characterattri` | 69 | `FacDetail` 阵营细分（CheckType=20 用） |
| `levelcfg_level` / `levelgroup` / `chapter` | 530 / 48 / 36 | 关卡→章节→类型/难度 |
| `levelcfg_traininglevel` / `traininglevelclass` | 43 / 5 | 教学关（CheckType=16/17 用） |

每日活跃度合计 **120**、每周 **220**，与任务表逐条相加的结果一致（`T2` 测试守着这两个数）。

### 周期口径

跨天以 `globalconfig.DailyChangeHour = 5` 为准，即 **UTC+8 05:00**；跨周为周一 05:00。
该判断在 `Domain/GameClock.cs` 独立实现，**不复用** `DailySignService` 的 **06:00** 签到口径（`S1` 测试同时断言两者）。

跨日/跨周时，上一周期「已达标未领」的常规奖励会经 `MailStore.AddSystemMail`
以 `MailID 3000001`（日）/ `3000002`（周）补发，随后清零该周期的任务状态、计数、
活跃度虚拟道具（`1001`/`1002`）与每日购体次数（`logic[13]`）。

### 存档兼容

`PlayerState.Defaults()` 仍被 `GoldenTests` 逐字节比对，所以任务状态**全部惰性建键**：
`taskDay`/`taskWeek`/`taskStatus`/`taskCounts`/`taskActivity`/`medalPos`/`sevenDayRewardIdx`
只在第一次真正写入时插入。`S10` 测试断言纯只读查询不会改动 `Defaults()`。

任务系统的启用以 `taskDay` 是否存在为开关（`TaskService.IsActive`）。这条门槛让
`tests/golden/g3` 的 oracle 存档（不含任务键）保持逐字节等价——登录时不写任何任务状态、
`mid=16` 原样回放、`mid=147` 不续期；真实存档在客户端第一次发任务协议时自动建键。

### 协议

| mid | 方向 | 行为 |
|---:|---|---|
| 40 | C→S | 单任务领取 → `23(source=9)` → `12` → `16` → `10` |
| 136 | C→S | 按类型一键领取（`f3` packed/非 packed 都收）；`activity_id=10004` 走七日挑战 |
| 142 | C→S | 七日挑战里程碑领取 → `23` → `12` → `147` → `10` |
| 146 | C→S | 功能锁位掩码 → `logic[26]` |
| 179 / 184 | C→S | 换副官（`EV=19`）/ 主界面互动（`EV=3`）→ `16` → `10` |
| 159 / 160 | C→S | 教学关进入 / 结算（写 `levels`，推进 `CheckType=16/17`） |
| 91 / 93 / 181 / 182 | C→S | 战令领奖 / 买等级 / 赛季浏览 / 赛季邮件 |
| 195 / 197 | C→S | 名片读取（`mid=196`，含 20 槽勋章墙）/ 名片背景写入 `props[23]` |

`mid=12` 的 `MSG_ItemInfo` 增加 **`f4 pos`**（仅在装备了勋章时出现），
因此勋章在背包里能显示槽位、名片墙能对上号；未装备时字节与既有 oracle 完全一致。

`mid=147` 的活动窗口会随抓包日期固化（官服 40004 赛季 `EndTime=1794171599`，即 2026-11-09）。
本地时钟越过它时客户端会把战令页判为过期，因此登录补丁把已过期窗口续到「现在 + 30 天」——
**仅对已启用任务系统的存档生效**，oracle 字节流不受影响。

### 事件路由

`TaskTracker` 把玩法事件映射到 `TaskCfg.CountsByEvent`：配置里 `CountParam1/2/3` 是一组筛选项，
0 表示不限，所以同一事件要按下标逐个传参（例如 `EV=8` 的 `(2,1,0)` = 每日、`(3,5,40003)` = 战令 40003）。
`TaskEvaluator` 实现 `CheckType` 0..24；`15/18/19`（载具）严格返回未达标，不伪造完成态。

### 实现入口

| 文件 | 职责 |
|---|---|
| `Domain/TaskData.cs` | 机器生成的配置表（544 任务 / 274 计数 / 3491 奖励行 / 350 战令奖励 …） |
| `Domain/TaskCfg.cs` | 解析上述表 + 事件与判定常量 + 索引 |
| `Domain/GameClock.cs` | `05:00 UTC+8` 换日 / 周一换周（独立于签到的 06:00） |
| `Domain/TaskState.cs` | 惰性存档字段读写（`taskDay`/`taskStatus`/`taskCounts`/`medalPos` …） |
| `Domain/TaskTracker.cs` | 玩法事件 → 计数 id 的路由 |
| `Domain/TaskEvaluator.cs` | `CheckType` 0..24 的达标判定 |
| `Domain/TaskService.cs` | 周期重置、邮件补发、评估、领取 |
| `Domain/TaskProtocol.cs` | `mid=40/136/142/146/179/184/195/197` 的应答帧组装 |
| `Domain/BattlePassService.cs` | 战令经验/等级/领奖/买等级 |
| `Domain/ItemLedger.cs` | 统一物品增减并挂任务计数、勋章槽位 |
| `tools/carve_task_tables.py` | 从 `capture/hit_1.bin` 提取全部配置表 |
| `tools/gen_taskdata.py` | 生成 `TaskData.cs`（复现：先 carve 再 gen） |

### 证据与验证

- `tests/NldServer.Tests/TaskSystemTests.cs`（T1..T5）配置表完整性与数量守恒
- `tests/NldServer.Tests/TaskStateTests.cs`（S1..S10）状态机语义、周期、勋章槽位、`Defaults` 稳定性
- `tests/NldServer.Tests/TaskWireTests.cs`（W1..W13）真实 `SessionHandler` 打帧：领取/一键领取/互动/换副官/
  功能锁/战令/七日挑战/教学关/名片/登录帧重建，含 `--save 0` 无副作用
- 套件总计 **84/84 PASS**（原 61 项 oracle/业务测试 + 新增 23 项任务系统测试）
- `evidence/task-system/` 生成表 JSON、`tests-final.txt`、`live-gateway.log`、`live-state.json`
- 真实网关实测：`mid=184` → `16,10`；`mid=40` → `23(source=9),12,16,10`，`5010007` 落盘为 2

## G4：真实差分结果

执行命令（server-net 工作目录）：

```powershell
pwsh -NoProfile -File .\tools\diff\diff_run.ps1
```

工装复制只读 oracle 到独立目录并设固定随机 seed，原文件哈希保持不变。两端分别运行在 32011/32012，使用同一 NldCli 二进制和相同输入。宿主系统 TEMP 不允许子进程写入，因此仅给工装及子进程设置工作区 evidence/g4/tmp 作为 TEMP，内部仍为 nld-diff/{run}/{py,cs}/{server,capture}。

Python 使用真实时钟；仅 C# 通过 IRequestClock 按观察到的每次抽卡时间注入，存档不掩码。上行 wire 全字节比较，下行重算掩码后的帧长度并逐帧比较，唯一字段掩码如下：

| mid | 掩码路径 |
|---|---|
| 4 | f2 |
| 18 | f3 |
| 15 | f2 内 f1=6 的子项 f2 |
| 33 | 每封邮件 f2/f8 |
| 21 | packed f4/f5 的时间值，保留元素个数 |
| 177 | 每条记录 f2；区间盲发的 BattleResult 不掩码 |

日志只去时间前缀、归一化两端监听端口和 loopback 临时 peer 端口；下行日志先与全量帧匹配，再应用同一时间掩码，业务行不丢弃。成功抽卡/特别任命会覆盖原实现的收帧计数变量，C# 保留这项可观察日志行为。

| scenario | 上行帧 | 下行帧 | 帧/日志 | 存档 fc /b |
|---|---:|---:|---|---:|
| sweep | 6 | 240 | PASS | 0 |
| stars | 11 | 449 | PASS | 0 |
| raffle | 5 | 43 | PASS | 0 |
| exchange | 3 | 36 | PASS | 0 |
| raffle_log | 3 | 34 | PASS | 0 |
| all_pools | 17 | 88 | PASS | 0 |
| guide | 5 | 65 | PASS | 0 |
| name | 3 | 34 | PASS | 0 |

证据：[结果](evidence/g4/20261111_112008_710/result.json)、[真实命令输出](evidence/g4/verification.txt)、[样例 fc 输出](evidence/g4/20261111_112008_710/name/fc-savestate.txt)。19 项掩码自检通过；[掩码外 mid=11 字节变更](evidence/g4/20261111_112008_710/negative-control/result.txt)使比较器真实退出 1。

## G5：发布版与 MuMu

发布版以仅 --hold 60 的参数在隔离默认目录启动，60.2173061 秒自然退出 0；35 组回归和 8 个发布版 NldCli 场景通过。Windows PowerShell 启动、helper restart_srv、按端口停止均真实验证。MuMu 在线，实际通过客户端继续已有教学并进入大厅；再次运行 start.bat 后无额外手动输入进入大厅。客户端 sub=999 上报得到 guide=1000，未直接改档覆盖进度。

证据：[G5 结果](evidence/g5/result.json)、[冷启动](evidence/g5/20261111_115926_826/cold-start.json)、[大厅截图](evidence/g5/live/restart-lobby.png)、[日志](evidence/g5/live/gateway.log)。进程 PID 和现场存档会变化，应实时核对，不能把这些历史状态视为当前状态。

## 已知差异与剩余项

- 允许的时间字段差异仅限上述路径；持久化存档必须逐字节一致。
- 日志文件名由旧名称改为 srvnet.log；输出正文、失败吞异常语义保持。
- battle-result 保留 no-op；level_ids 从捕获目录读取；默认只监听回环地址。
- NldCli 的 guid-time-ms 与 C# 的 NLD_TEST_CLOCK_FILE 都是差分测试注入项，正常启动不使用。
- 未实现完整战斗模拟、公告/活动/支付/排行/联机服务；通用 ack 不代表业务已实现。G5 的大厅验证不等于所有未实现场景都通过。
- 阶段 6 的历史引用扫描策略存在原计划字面冲突，需明确历史原文、迁移对照与非目标工具的精确例外后才能判 G6；检查结果与例外清单均须落盘，不能静默忽略命中。
- 阶段 6.5 尚未执行：包括原源码注释/缺失邮件默认文案及全部术语统一。阶段 6 清单 C 的三份提示词已原样移入 archive/python-era，哈希见 evidence/g6/archive-manifest.csv；阶段 7 的目录与索引收尾尚未验收。当前不宣布整体迁移结束。

### 有据偏离 oracle 的两处（2026-11-11 新手引导复审）

这两处是**服务端主动不复制 oracle 行为**，不是迁移遗漏。完整证据见 `evidence/guide-audit/report.md`。

| # | 位置 | oracle 行为 | 现行行为 | 理由 |
|---|---|---|---|---|
| 1 | `Sessions/SessionHandler.cs` `GuideReply` | `mid=59` 应答的 `MSG_LogicUint` 子消息长度写死为 4 | 按真实长度构造 `Wire.Ld(2, ...)` | 长度 4 只在 step 与 nv 都 < 128 时成立。nv ≥ 128 时内层为 5 字节，长度字段短于实际内容，整条 `mid=15` 成为不可解析的 protobuf。实机 47 条应答中 9 条非法（`evidence/guide-audit/mid15-validation.json`）。step<128 且 nv<128 时字节完全不变，G3 字节等价向量未受影响（35/35→36/36 PASS）。 |
| 2 | `server/battle_mids.txt` | `120-220` | `120-175,178-220` | 原区间把 BattleResult `0a1a<guid>1001` 发到 `177 = G_Clt_RaffleLog`，其 field 1 是 `repeated MSG_RaffleData`（itemId/time/no），客户端会解析成一条乱码动员记录，污染或顶掉记录页。实机证据 `evidence/guide-audit/srvnet.log.snapshot.txt` 第 4338-4340 行。 |

第 2 项改变了差分输入数据文件：G4 差分必须让 oracle 侧使用同一份 `battle_mids.txt`，否则两侧依据不同数据下发必然不等价。该偏离由 `--battle-mids` 参数可覆盖，显式传 `120-220` 可复现原行为。

### 新手引导相关的已确认但未修复项

- `mid=16`（`G_Clt_ActorTask`，**任务表**）：**已在任务系统落地时修复**（见上文「任务系统」一节）。
  官方登录帧携带 173 条 `MSG_TaskInfo`（id `5010001`–`5301106`，status 全为 1）与 14/36 条 `counts`；
  现在只要存档已启用任务系统，登录时就用真实 `taskStatus`/`taskCounts` 重建整帧，
  各业务（互动、结算、扫荡、抽卡、改名、养成、邮件）也会推 `isAll=0` 的增量帧。
  oracle 存档（无任务键）仍原样回放，字节等价不变。
  `capture/level_ids.txt` 的 173 个 ID 来自任务帧。正常模式下，`--unlock` 和全量 `mid=18` 使用 `StageData` 的关卡表，外加显式指定的扩展关卡。加载存档时会移除历史清单中确认属于任务的关卡条目。`--tutorial-reward 0` 保留历史回放行为。
  证据：`evidence/guide-audit/official-tutorial-capture-20261112.md`。
- `logic[11]` 是**官服真实存在的第二槽位**（`2026-11-12` 实测校正）。此前的「实现副产物」结论错误：
  官服登录全量帧 `mid=15`（isAll=1）确实不含 id=11，但教程期间用**增量帧**下发
  `logic[11]`，实测序列 `1,5,21,53,117,373,4469`。本网关 `logic[step]=sub+1` 的写入方式与之一致。
- `logic[25]=999` 是**哨兵值，必须原样回显**（`2026-11-12` 修复）：官服实测序列
  `4,5,6,7,8,9,10,11,12,999`，999 之后再无 `id=25` 帧。旧 oracle 无条件 `sub+1` 会回 1000，
  越过哨兵。`SessionHandler.cs` 现以 `GuideSentinel=999` 特判，属**有据偏离 oracle**。
- `FramePatcher.Patch()` 内的 `mid=26` 分支曾**嵌套调用 `StateAccess.Run`**，而 `Patch` 本身已持有
  `StateAccess.Gate`（`SemaphoreSlim(1,1)`，不可重入），导致登录帧流稳定死锁在 `mid=21` 之后，
  `mid=15`/`mid=18` 永不下发。已改为直接读锁内数据。该缺陷由并行会话引入，非迁移遗留。

## 历史提示词归档索引（阶段 6 清单 C）

这些文件保持原始字节，正文的旧命令与行号只描述当时版本，不能直接用于现行网关。该清单实际涉及 13 份既有文档（6 重写、4 注记、3 归档），原计划摘要中的 12 不是逐文件计数。

| 原路径（相对于 xs_work） | 现路径（相对于 xs_work） |
|---|---|
| server/GUIDE_FIX_START_PROMPT.md | archive/python-era/GUIDE_FIX_START_PROMPT.md |
| server/GEMINI_START_特别侦察修复.md | archive/python-era/GEMINI_START_特别侦察修复.md |
| server/GEMINI_START_动员记录修复.md | archive/python-era/GEMINI_START_动员记录修复.md |
