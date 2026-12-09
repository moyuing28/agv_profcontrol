# SampleProject 项目说明

本项目是 ProfControl 宿主中的 C# 脚本，入口为 `ProfControl.SampleProject : IAppScript`，通过 partial class 拆分文件。依赖宿主地图、AGV、货物模型和 API，不能作为独立控制台程序运行。

本文说明当前实现；开发过程和历史变更见 Git。功能修改后同步更新对应章节，避免把旧阶段说明与当前行为混用。

## 两种搬运模式

| 模式 | 创建入口 | 调度方式 |
| --- | --- | --- |
| 单件／多个点到点 | `CreateCargoMoveTask(IEnumerable<CargoMoveRequest> tasks)` | 每件指定货物和最终货位，按实时状态逐步清障、填充、正式搬运或到位确认，可多车并行 |
| 整巷批次搬运 | `CreatePocketMoveBatch(sourcePocketNames, targetPocketNames)` | 来源按巷道分组轮转派车，目标巷道和具体货位动态分配 |

单件与多个点到点共用一个接口，分别传一条或多条。当前只允许一个未结束业务批次，不支持追加点到点任务，也不支持两种模式混跑。两种模式共用执行器、停车和批次查询，采用各自的调度规则。

## 文件职责

| 文件 | 职责 |
| --- | --- |
| `script.cs` | 配置、初始化、启动测试、每秒调度及 HTTP 服务 |
| `Models.cs` | 请求、业务批次、客户明细、执行步骤及查询快照 |
| `MapConfig.cs` | 地图分类缓存、巷道入口、深浅顺序和朝向校验 |
| `PointToPointScheduler.cs` | 点到点接单校验、硬前置、实时候选生成与排序 |
| `PointToPointDistance.cs` | 有向导航距离、路线可达性与稳定排序 |
| `PointToPointDispatch.cs` | 点到点派车、FINALIZE、执行反馈和完成统计 |
| `CargoResources.cs` | 点到点实时货物、No-hole、访问货位预约及归属检查 |
| `CargoBatchManager.cs` | 整巷批次创建与派发、两种模式的进度和详情查询 |
| `TaskCreator.cs` | 空车移动、内部旧清障规划辅助函数、现有测试入口 |
| `TaskExecutor.cs` | 车辆搬运状态机、取放反馈、容量预留及货物巷道锁 |
| `ParkingDispatch.cs` / `AgvParking.cs` | 动态停车、出库与初始化摆车 |
| `CargoInitializer.cs` / `CargoEditor.cs` | 清货、位置查询及货物增删改 |
| `StationOptions.cs` | 有货站点、空货位查询 |
| `HttpApi.cs` / `AgvFaults.cs` | HTTP 路由、AGV 故障查询和上报 |
| `SampleProject1109.csproj` / `project.config` | 编译引用、源文件与宿主配置 |

## 点到点接单

```csharp
var result = CreateCargoMoveTask(new[]
{
    new CargoMoveRequest
    {
        TaskNo = "T001", CargoTag = "000012",
        ToMark = "63"
    },
    new CargoMoveRequest
    {
        TaskNo = "T002", CargoTag = "000014",
        ToMark = "65"
    }
});
if (!result.Success)
    Tools.trace(result.Error);
else
{
    Tools.trace($"已接收批次：{result.BatchId}");
    var detail = GetBatchDetail(result.BatchId);
}
```

货物及站点号仅为示例，使用时按实际地图填写。旧的四参数 `CreateCargoMoveTask(...)` 和公开站点搬运入口已经移除。

| 请求字段 | 含义 |
| --- | --- |
| `TaskNo` | 本次提交内唯一的客户任务编号 |
| `CargoTag` | 商品车唯一编号，按字符串保存；请求不再包含 CargoName |
| `ToMark` | 最终货位的站点 Mark，不能填巷道名称 |
| `AgvName` | 默认 `"00"` 自动选车，也可指定实际车辆名称 |
| `Priority` | 默认 0；越小越优先，同值按提交顺序 |
| `ReleaseTime` | 默认空，立即可参与调度；填写后按现场本地时间等待释放 |
| `PredecessorTaskNos` | 默认空；当前业务无需填写，只允许引用本次提交中的其他任务 |

同一目标巷道按最终货位从深到浅自动建立硬前置。优先级允许跳过受阻任务；释放时间和硬前置必须满足。

整批校验任务号、货物、最终目标重复，货物唯一性、数量为 1、站点及朝向配置、指定车辆和前置循环。最终目标允许已有货物，也允许客户货物已经到位。任一校验失败均不登记批次。

成功返回 `PointToPointCreateResult`：`Success`、`Error`、`BatchId`、`Tasks[]`（每条为 `TaskNo`、`ItemId`）。没有顶层 `ItemId`。成功表示接收，接单函数本身不派车；最近一轮主调度再处理。

## 点到点动态调度

货物起点每次查询实时位置；明细 `SourceMark` 只是接单快照。巷道货位按深到浅连续存放（No-hole），只能取最外侧货物，只能放到连续区域外的下一个空位；空巷道从最深位开始。每位一件、每车一件，已完成客户货物不可再搬。

| 动作 | 作用 |
| --- | --- |
| `CUSTOMER_MOVE` | 源货物可取且最终目标准备好后，正式搬至最终目标 |
| `RELOCATION` | 临时移走源端、目标端或未来客户货物的阻挡 |
| `FILLING` | 使用不属于客户任务的普通货物，填入目标深处的下一个合法空位 |
| `FINALIZE` | 已在最终目标时，检查条件后零搬运确认完成，不占 AGV、不创建 TaskInfo |

目标端依次清除占位障碍、保护深处未完成客户货物、填充深处空位，再判断最终目标能否放入。源端可独立生成当前一步清障。正式搬运必须两端准备完毕，不先取客户货物上车等待目标。

Relocation 只取可取的最外侧货物，临时目标必须在其他巷道；源端清障还排除所属客户任务的最终目标巷道。合法目标中选载货距离最短者，并列按目标巷道唯一键、站点号确定。Filling 每条来源巷道只考虑最外侧普通货物，优先使用能同时清除此客户源端阻挡的合法货物，否则选载货距离最短者，并列按来源巷道唯一键、站点号确定。

同巷道任务先清源；客户货物暴露后按假设取走的状态检查能否立即放到最终目标，不能则先暂存到其他巷道。临时搬运恰好到达客户最终目标不会自动完成客户任务，仍需单独 FINALIZE。未释放或等待前置的客户货物也纳入未来货物保护。

候选按客户优先级、提交顺序及动作阶段排序，同一任务优先目标端准备。对同货物、同源或同目标的冲突候选保留排序靠前者。扫描时遇到锁、预约、容量、路线或车辆不满足，继续检查后续动作。每成功派发一个动作或完成一次 FINALIZE，立即按最新状态重新生成候选。

载货距离采用 `MapAnalysisInfo` 有向导航距离，含去回程不对称；不可达、无效距离不参与。普通派车选择到源位空载路线最短的可用车辆，并列按实际 AGV 名称数值排序；卸货后续单保留当前车辆优先的原有流程。空载路线经停车出口（如适用）、源入口到源位；载货实际路线另检查经过源、目标入口的可达性。忙碌和返程车辆不提前接单。当前不按预计完成时间选车，也没有新增速度参数。

`GetPointToPointCandidates(batchId)` 是只读预览：返回 `Success/Error`、`Candidates`、`Tasks`。候选包含动作、实际货物、实时起终点、`LoadedDistance` 和原因；任务诊断包含候选数、等待原因和 Notes。预览不派车、不预约、不执行 FINALIZE，也不检查车辆可用性及巷道锁准入，不能直接作为下发指令。

## 整巷批次调度

```csharp
var result = CreatePocketMoveBatch(
    new[] { "07", "08" }, new[] { "01", "02", "03", "04" });
if (result.Success)
    Tools.trace(result.Batch.BatchId);
else
    Tools.trace(result.Error);
```

参数传巷道子分类名称集合，来源与目标不能重叠。接单记录当时货物身份，跳过空来源，全部无货则拒绝；后来新增货物不自动加入。创建结果提供 `RequiredCount` 和 `TargetCapacities` 容量快照，容量不足时允许接收，派车时逐件等待。

来源按 `取货优先级组` 轮转，各巷道从外到内取货；前组暂不可派时继续后组。目标按 `卸货目标并行组` 组内轮转，整组无可用容量后使用下一组。未配置的来源、目标按本批次列表追加到最后一组，具体分组以 `script.cs` 为准。

派车时确定目标巷道并预留容量，取得目标锁后才分配具体可进入的最深空位。派车后不途中切换目标巷道。身份或执行关联异常进入 `NeedsReview`，保留需要核对的资源，不改搬其他货物。


## 地图和标识约定

巷道锁释放统一延迟至少 1 秒。取货巷道锁在第一台 AGV 取完货、驶出取货巷道入口时登记延迟解锁；同巷道取卸时取货锁与卸货锁同键，随卸货锁一并释放。卸货巷道锁在第一台 AGV 取货完成（`DropReady`）时加锁。卸完货后不经过卸货巷道出口：在同一调度临界区优先给当前车辆续接可执行取货任务，成功后车辆从卸货位直接前往下一取货巷道入口，并把旧卸货巷道锁交接给下一段任务，等该任务到达取货巷道入口时（`GoPickEntrance`）才登记 1 秒延迟解锁，此时原本等待该巷道的第二台 AGV 才能出发卸货。若没有可接任务则直接回家，车辆还停在卸货巷道内，等确认驶出该巷道后才登记该锁的 1 秒延迟解锁。来源巷道仍被锁住的等待任务不参与本次续单，刚退出的旧巷道也不例外。没有可接任务且停车暂不可用时，车辆保持旧锁等待重试。停车入库到位后立即登记停车完成，停车巷道锁独立延迟释放。延迟与交接期间其他车辆仍不能申请该巷道。调度每秒轮询，实际释放可能晚于 1 秒。

- `车库位`：货物存放站点的总分类，用于库位筛选，不是 AGV 停车位；取放货区域由朝向子分类决定。
- `车库位朝右`、`车库位朝上`、`车库位朝左`、`车库位朝下`：四种朝向子分类，名称同时也是货物区域名称。每个车库位站点只配置其中一个朝向，并保留所属巷道分类和 `车库位` 总分类。
- `入口`：每条巷道需要唯一入口。货物入口可以同时属于“车库位”，此时必须是最外侧库位，并配置唯一朝向；正常计入容量、货物查询、No-hole 和访问预约。独立入口仍支持；停车入口也可兼作最外侧停车位，参与占用和出库阻挡判断。
- `agv停放点`：AGV 实际停车位；入口兼作停车位时必须在最外侧，外侧车未离开前内侧车不可出库。
- `01`～`25`：货物巷道子分类名称，保持两位数字格式，在 `script.cs` 的 `巷道子分类名称` 中配置；当前巷道批次要求每个分类完整对应一条物理巷道。
- `卸货目标并行组`：卸货目标的分组优先级，当前为 `{01,02}` → `{03,04}`。组内轮流分配，整组没有可用容量后才使用下一组；在途预留计入容量，无需等货物全部实际卸完。未配置的批次目标追加到最后一组。这不改变来源取货顺序。
- `取货优先级组`：来源巷道的派车先后，当前为 `{07～15}` → `{17～25}`。两者是同一个批次内的同一条搬运流程，只是顺序不同：优先派 06～15，组内按巷道轮询；优先巷道暂时派不出车时，空闲车辆直接接着派 16～25，不返程、不重建任务。未配置的来源巷道按批次来源列表追加到最后一组。优先级只决定派车尝试顺序：前面的巷道暂时不可派（外侧未清、巷道锁未释放、无空闲车、容量不足）时，后面的巷道会先派出去，并先占取货锁、卸货容量和卸货准入。
- `BelongPocketLines` 表示站点所属巷道；`OrderStations` 是从内部到门口的拓扑顺序，不要按站点编号排序。
- 内部 `PocketKey` 使用巷道首站 Mark，不等于入口编号，也不等于子分类名称。
- `CreatePocketMoveBatch(new[] { "01" }, new[] { "03" })` 的参数是子分类名称，不能传内部 PocketKey 或入口站点号。
- 旧地图示例：02 巷道为 `4 → 38 → 36 → 7 → 67`，入口 67；03 巷道为 `3 → 18 → 22 → 23 → 25`，入口 25。该示例不代表新地图配置，不可把示例编号写死为通用规则。
- 源端到达入口后登记至少 1 秒延迟释放锁，沿用当前项目约定；入口兼作库位时同样如此，不新增车辆离巷检测。返程离巷判断仍要求车辆停稳、On 非空且位于原巷道之外。

## 地图配置缓存

`Init()` 在初始化场景及启动调度之前调用 `LoadMapConfiguration()`。配置保存在当前 `SampleProject` 实例内，运行期间只读，不使用跨实例的静态全局变量。`SubCategoryCollection` 只在此加载流程读取；停车巷道仍由 `LoadParkingLanes()` 在启动时使用缓存分类构建并校验。

- 缓存分类的站点列表和编号集合、物理巷道的入口与深浅顺序、巷道分类名称到内部 Key 的对应关系、货位朝向区域。
- 启动时汇总缺失分类、入口不唯一、重复货位、巷道分类不完整、朝向缺失或重复等问题。无效巷道不用于批次创建、入口准备及卸货容量计算；朝向错误仍在取放货时保持等待。
- `CreatePocketMoveBatch()` 只接受 `巷道子分类名称` 中已加载且校验通过的名称。站点查询也只返回通过巷道校验的配置；`GetSelectableStations(true)` 返回所有有货货位，`GetSelectableStations(false)` 返回所有空货位。查询不检查外侧阻挡、巷道锁或任务预留，不等同于卸货准入。
- 货物有无、连续可达空位、AGV 可用性、锁、容量预留均实时计算。缓存中的站点对象用于读取当前货物状态，不缓存 `IsEmpty()` 结果。
- 本版本不支持运行期间修改地图或分类后自动生效，也不提供在线刷新。修改配置应在任务结束、确认现场状态后重新加载脚本；重新加载会执行现有测试货物及车辆初始化，不能作为无副作用的刷新操作。不要重复调用 `Init()` 刷新配置。

`mapConfigurationLoaded` 防止同一个脚本实例重复加载。调度周期为 1 秒，每轮按需读取货物及车辆当前状态，不会每秒重建地图配置。

## AGV 动态停车和出库

`LoadParkingLanes()` 从“agv停放点”识别物理巷道、深浅顺序及唯一入口。配置异常时输出原因并禁用相关停车安排。

回家时 `TryPark()` 按入口距离优先检查没有进出车辆的停车巷道，在该巷道选可进入的最深空位；外侧有车挡住的空洞不会被选中。使用 `ParkingLane.Owner` 占用巷道、`parkingTrips` 记录预留，先去入口再去停车位。`UpdateParkingTrips()` 确认停车完成后更新 `parkedAgvs`，释放 Owner。

派车使用 `CanLeaveParking()` 过滤正在回家、巷道忙或外侧有 AGV 遮挡的车辆，再选择合适的近车。出库由 `StartFromParking()` 占用巷道并进入 `GoParkingExit`；确认到入口后 `FinishParkingExit()` 解除占用和停车记录，恢复搬运目标与状态。

出库串行：`DispatchCargoItem()` 派车时若该车仍停在停车位，必须先取得 `ParkingStartToken`；上一台还没在 `FinishParkingExit()` 里释放令牌时，本轮不再派下一台（等待原因“等待上一台车驶出停车区”）。这样派单顺序等于起步顺序，不会出现后派的车先动。场内续单车（`ContinueOrPark`）不在停车位，不受令牌限制。令牌有兜底释放：任务结束、转 `NeedsReview`、车辆已离开停车位或等待超过 10 秒都会释放，避免整批停止派车。

`parkingstaID` 仍用于初始化摆车；运行中回家不依赖固定 `homestaID`。停车区暂不可用时车辆保持当前位置等待，公共通道上的等待和拥堵仍依赖地图与宿主交管。

## 执行反馈、预约和巷道锁

货位预约、容量预留和通行锁分别维护：预约防止动作争用货物和两端外侧访问货位，容量预留防止目标超分，`PocketLocks` 控制实际巷道通行。预约不等于获得巷道锁。

点到点派单原子预约货物、源目标及外侧访问货位（不含入口）。取货成功后释放不再需要的源端预约，保留货物及目标预约；放货成功后释放剩余预约。每次释放均核对原 TaskInfo 对象和任务归属。

普通跨巷道执行流程：

```text
派车 → GoParkingExit（如适用）
→ GoPickEntrance → GoPick → Picking → Picked
→ GoPickExit → GoDropEntrance → InitPosition → GoDrop → Dropping → Dropped
→ 成功续单后 Finished，或 GoHome → 停车完成后 Finished
```

项目保留现有物理执行流程：取货后仍需驶到源入口才登记延迟解锁，不采用仿真器的“Pickup 完成即解源锁”。锁释放统一至少延迟 1 秒，实际释放受每秒轮询影响。目标锁在取货完成后的卸货准入阶段申请。

源位等于入口时直接向源位下发 pick，省去入口普通移动；取货完成且卸货准入通过后，省去同点源端驶出移动，按原约定登记源锁延迟释放。目标位等于入口时直接下发 drop，不先发 detectObject。深处取货仍先到入口，深处跨巷道放货仍先在入口执行 detectObject；到达入口只确认 `Arrived`，随后进入 `InitPosition` 单独等待入口重定位完成反馈（`StationActionFinished`），重定位完成且卸货准入通过后才下发 drop。到达与动作完成拆成两个状态机，避免同一次轮询里既要确认到位又要读到动作完成。同巷道直接前往目标位并持续持锁。卸完优先续单，不额外经过目标出口；成功后把旧目标锁交接到下一段任务，确认驶出后才延迟释放。无可接任务则动态停车，停车暂不可用时保留锁等待。锁释放和交接检查归属。

点到点取放前及完成反馈时复核货物、预约、锁、No-hole 和未来客户保护；反馈成功才同步库存及进度。指令异常或归属不符进入 `NeedsReview`，不自动释放尚需核对的资源或重复派发；客户已完成的状态不因车辆收尾异常撤销。

`SimulateStationActions = true` 时，取货、放货和入口重定位按 `PickDropDelay`（当前 10 秒）仿真；false 时等待 `ActionState == "FINISHED"` 且 `ActionType` 与下发的 `staAction` 一致，无延时成功兜底。入口重定位仿真计时从车辆到达入口、进入 `InitPosition` 开始。

实机对接层应在新动作开始时更新／复位 ActionState，避免沿用上一动作结果。当前脚本通过 `MoveToOtherArea` 同步软件货物归属，对接层不应重复转移；软件校验不等于实物检测。路线执行、路口冲突和安全避障依赖宿主及车辆控制系统。

## 查询、编号与完成时间

`GetBatches()` 返回最新在前的批次快照；`GetBatchDetail(batchId)` 返回明细及执行步骤快照，不存在返回 null。查询不推进状态。

| 字段 | 含义 |
| --- | --- |
| `BatchId` | 一次接收的业务批次 GUID |
| `ItemId` | 一条客户货物明细的 GUID |
| `TaskNo` | 调用方填写的客户任务号 |
| `Steps[].TaskId` | 一次实际搬运的执行编号 |
| `Steps[].Sequence` | 明细内执行步骤顺序 |
| `ExecutionTaskId` | 点到点最近一次实际搬运编号；追踪完整过程查看 Steps |
| `CargoTag` | 与类型共同识别货物的字符串编号 |

点到点 `Items[].Steps` 是已派发搬运历史，不是候选清单或预先规划的完整队列。`PointAction` 标识动作类型，`PointDropCompleted/DropoffCompletedTime` 记录放货反馈。FINALIZE 记录在客户 `CompletionAction`，不伪造车辆步骤。步骤类型包含 `Clearance`、`Staging`、`TargetMove`、`Filling`。

点到点客户在正式搬运最终目标放货完成，或 FINALIZE 确认时完成。Relocation、Filling 不直接完成所属客户。`CompletedCount` 是客户完成数，与 `CompletedStepCount` 不同。

| 时间 | 点到点模式含义 |
| --- | --- |
| 明细 `CompletedTime` | 此客户完成时刻 |
| 批次 `CustomerCompletedTime` | 最后一个客户完成时刻 |
| 批次 `CompletedTime` | 已派步骤 Finished、预约及货物巷道锁收尾完成的时刻 |

客户全部完成而车辆尚未收尾时，显示“客户完成，车辆收尾中”。整巷模式沿用原有完成统计，客户与步骤的完成边界不能直接套用点到点规则。目前未新增 `SystemMakespan` 指标。

## 货物管理和 HTTP 接口

所有业务货物统一为“商品车”，类型在 script.cs 的 CommodityCargoName 中固定。货物管理和点到点接单只传编号，编号在商品车中唯一；不支持通过修改接口切换类型。内部执行记录和查询结果仍保留 CargoName 用于身份核验，调用方无需选择。旧品牌货物不会自动转换，须在无任务时统一配置后使用。/api/cargoTypes 已移除，前端应移除类型下拉和该路由调用；/api/cargos 仅列出商品车。

- `GetCargoTags()`：返回商品车当前非空、去重、排序后的编号，含车载货物；列表不代表可搬运。
- `TraceCargoLocations(cargoTag)`：输出指定编号位置，不传参输出全部货物。
- `AddCargo(cargoTag, stationMark)`：在空货位对应朝向区域添加一件货物，宿主需预先配置名为“商品车”的 CargoInfo。
- `UpdateCargo(cargoTag, newCargoTag)`：仅修改编号，位置不变。
- `DeleteCargo(cargoTag)`：删除指定单件实体，不清空整站。
- 货物编辑返回 `CargoEditResult`；存在未完成任务、批次、清障队列或巷道锁时拒绝。修改和删除要求货物唯一、数量为 1 且位于有效货位，拒绝编辑车载货物。
- `GetSelectableStations(true/false)`：查询有货／空货位，不等于当前可派车或可直接放入。
- `CreateMoveTask(toMark, agvName = "00")`：空车移动。

HTTP 服务当前监听 `http://*:8088`，启用 CORS。路由以 `HttpApi.cs` 为准：

| 方法 | 路由 | 用途 |
| --- | --- | --- |
| GET | `/api/agvs`、`/api/tasks` | 车辆和执行任务 |
| GET / POST | `/api/agvFaults` | 故障查询／上报 |
| POST | `/api/agvFaults/clear` | 清除故障记录 |
| GET | `/api/pockets` | 巷道列表 |
| POST | `/api/createPocketMoveBatch` | 整巷批次接单 |
| GET | `/api/batches`、`/api/batchDetail` | 批次列表和详情 |
| POST | `/api/createMoveTask` | 空车移动 |
| POST | `/api/createStationMoveTask` | 单条商品车点到点接单，内部调用列表接口 |
| POST | `/api/cargoAdd`、`/api/cargoUpdate`、`/api/cargoDelete` | 按编号添加、修改、删除商品车 |
| GET | `/api/cargos`、`/api/cargoStations` | 货物及站点查询 |

HTTP 已提供单条点到点接单和商品车增删改；多个点到点任务一次提交及候选预览仍使用内部函数。入口同时属于车库位时，巷道货位数、所属巷道映射及站点视图均包含该入口库位。批次列表同时返回 CustomerCompletedTime 和 CompletedTime。`script.cs` 注释区保留内部函数示例。

## 初始化与当前测试

`Init()` 先加载地图配置，清空“车库位”分类站点的全部货物区域，再按 `script.cs` 中启用的 AddCargo 调用生成测试货物、输出位置并初始化 AGV 停车。当前具体货物编号、位置及分组均以代码为准，不在文档重复维护固定清单。重新加载会执行这些初始化动作。

当前启用 `TestPocketMoveBatchCreation(...)` 整巷批次测试，具体来源和目标以 `script.cs` 调用为准。`TestCargoMoveCreation()` 当前注释；切换到该测试会在 `TaskCreator.cs` 中一次提交五条点到点任务，商品车编号和最终目标 Mark 在其任务列表中填写。

整巷测试通过相邻的 `TestPocketMoveBatchCreation(...)` 调用切换，只启用一种。`script.cs` 调用旁的旧单件直搬注释已过时，实际以测试函数内容为准。两种模式共用 `TestCargoBatchQueries()`，启动时及每 10 秒打印进度。并行上限当前 4，调度周期 1000 ms。

用户已反馈点到点直搬、源端／目标端清障、填充、同巷道暂存、FINALIZE、多车并行、优先级及释放时间、目标深浅前置、客户货物清障和未来货物保护、来源锁受阻跳过等测试通过；最近五件点到点测试通过，整巷回归反馈无影响。该反馈覆盖已执行场景，不表示所有异常和现场组合均已验证。点到点功能现阶段暂告一段落。

## 全局暂停与恢复

`PauseGlobal()`、`GetGlobalPauseStatus()`、`ResumeGlobal()` 均无参数，返回独立的 `GlobalPauseResult` 快照。本轮仅提供后端公共函数，HTTP 接入由后续接口开发负责。恢复条件不满足或导航恢复失败时，函数返回 Success=false 和具体 Issues。

暂停先在 `cargoBatchSync` 锁内关闭派单及业务推进，再保存车辆目标、业务阶段、停车导航和站点动作状态，取消所有车辆导航。暂停期间调度循环只观察暂停状态和锁存动作完成结果，不转移软件货物归属、不推进业务、不释放业务锁。普通新任务、批次及货物编辑入口拒绝操作。重复暂停保留同一 PauseId 和原始快照，仅重试取消失败的车辆。

`IsPaused=true` 表示业务闸门已关闭，不代表车辆立即停止。`Stage=Pausing` 时查看每车的 NavigationCleared、PositionStable、ActionPending、Error 和顶层 Issues；导航清空、Idle 且画面位置连续稳定至少 2 秒，已开始动作完成，且无检查问题时，返回 `Stage=Paused`、`CanResume=true`。位置稳定是软件观测结果，不能代替实机停止确认。GET 查询及调度 tick 都会更新这些观测，不推进业务。

导航清空按 Tasks、RunningTask、SuspendTask 的数量及 CurRoute、CacheRoute 的路线数量判断，空集合或空路线对象不算残留。返回中同时提供 TaskCount、RunningTaskCount、SuspendTaskCount、CurrentRouteCount、CachedRouteCount 和 Idle，供日志定位具体阻塞项。

恢复只重新下发尚未到达的原导航目标，不重新设置站点动作或业务阶段；原地已完成的动作由状态机读取锁存结果后继续处理。成功恢复返回 `Stage=Running`、`IsPaused=false`，重复恢复不重复下发导航。某车下发导航抛异常时，对全部快照车辆重新取消导航，保留全局暂停及原快照，报告失败后允许重试。Success 仅表示此次调用结果；暂停已受理但尚未停稳时 Success 仍可为 true，应同时检查 Stage 和 Issues。

当前只恢复本脚本管理的导航。发现非业务导航、多个未完成业务、NeedsReview，或暂停期间车辆集合、上线状态、业务阶段改变时，拒绝自动恢复。暂停数据仅在内存，不支持脚本重载恢复；这一轮不含故障移车、上下线、人工移货及关联任务重排。真实动作依赖 VDA 对接正确复位和上报 ActionState，仍需宿主仿真及实机验证 TaskKillAll 对已开始动作的影响。

本次通过全部 C# 源码编译及隔离行为测试；隔离测试不执行 Init/Main，也不能代替宿主仿真。宿主验收建议分别测试空闲、多车途中、取货中、放货中、入口检测中、停车出入库，以及重复暂停/恢复，核对软件货物仅转移一次、任务阶段在暂停期间不变、原目标恢复正确。恢复失败测试应核对所有车重新取消导航且业务仍暂停。

## 已知边界与验证方式

- 批次、执行步骤、预约及停车占用均在内存，未实现持久化重启恢复；Cargo.Tag 也未做跨重启资产持久化。
- 已提供本脚本范围内的全局暂停与恢复；尚未提供故障移车、上下线、任务取消、NeedsReview 人工处置及故障货物处理接口。
- 未实现多业务批次并行、完整公平调度或自动死锁报告；没有可派候选时仍可能持续等待。
- 点到点计划下一动作时查询实时货位；在执行中发生人工移货、外部指令或归属变化，可能转入 NeedsReview。停车记录也没有完整外部移车自动对账。
- 运行期间不支持地图／分类在线刷新，修改后需在核对现场状态后重新加载脚本。

工程依赖本机 ProfControl DLL、Windows/.NET 环境，可通过宿主重新加载编译，也可用 Roslyn 配合宿主及 .NET 引用编译全部 C# 源码。单纯编译不验证地图或车辆行为；不要把执行 Init/Main 当成无副作用检查。

此前点到点改动已通过全项目编译和临时隔离验证；临时验证工具不在仓库，不提供已删除 tests 目录的运行命令。README 不加入 csproj 的 Compile 项，宿主文本过滤配置见 `project.config`。

入口兼作库位的适配已通过全项目编译、34 项资源隔离断言，以及含四种入口／深处取放组合的 189 项调度与执行隔离断言；此次地图下的多巷道搬运效果待现场验证。
