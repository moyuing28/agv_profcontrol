namespace ProfControl
{
    public partial class SampleProject
    {

        void ExecuteMoveTasks()
        {
            // 与创建入口共用锁，防止重复调度和资源检查、占用之间被其他创建请求插入。
            lock (cargoBatchSync) ExecuteMoveTasksCore();
        }

        void ExecuteMoveTasksCore()
        {
            if (globalPaused)
            {
                UpdateGlobalPause();
                return;
            }
            UpdateDelayedLockReleases();
            UpdateExitLockReleases();
            UpdateParkingTrips();
            UpdateParkingStartToken();

            foreach (var info in TaskInfos
                .Where(t => t.Status != TaskStatus.Finished).ToList())
            {
                try
                {
                    switch (info.Status)
                    {
                        case TaskStatus.None:
                            if (info.TaskType == TaskTypeEnum.移动任务)
                            {
                                AssignMoveAgv(info);
                            }
                            else
                            {
                                AssignAgv(info);
                            }
                            break;

                        case TaskStatus.GoMove:
                            if (Arrived(info, info.ToMark))
                            {
                                info.Status = TaskStatus.Finished;
                            }
                            break;

                        case TaskStatus.WaitPickRoad:
                            if (info.WorkAgv.IsFree() && AcquireRoad(info))
                                MoveStage(info, info.CheckpointMark, TaskStatus.GoPickCheckpoint);
                            break;

                        case TaskStatus.GoPickCheckpoint:
                            if (Arrived(info, info.CheckpointMark))
                            {
                                ReleaseRoad(info, "到达取货检查点");
                                MoveStage(info, info.PickEntranceMark, TaskStatus.GoPickEntrance);
                            }
                            break;

                        case TaskStatus.GoPickEntrance:
                            if (Arrived(info, info.PickEntranceMark))
                            {
                                // 已到达本段任务的取货巷道入口，释放上一段任务交接过来的卸货巷道锁。
                                RecyclePendingDropLock(info);
                                MoveStage(info, info.FromMark, "pick", TaskStatus.GoPick);
                            }
                            break;

                        case TaskStatus.GoPick:
                            if (Arrived(info, info.FromMark))
                            {
                                // 入口库位直接 pick 时，也在到达入口后回收上一段卸货锁。
                                if (info.FromMark == info.PickEntranceMark) RecyclePendingDropLock(info);
                                info.Status = TaskStatus.Picking;
                                info.StateTime = DateTime.Now;
                            }
                            break;

                        case TaskStatus.Picking:
                            if (StationActionFinished(info))
                            {
                                if (!CheckPointPickup(info)) break;
                                var fromStation = API.GetStation(info.FromMark);
                                var pickArea = GetStationCargoArea(fromStation, out var pickAreaError);
                                if (pickArea == null)
                                {
                                    WaitReason(info, $"取货位 {info.FromMark}：{pickAreaError}");
                                    break;
                                }
                                fromStation.MoveToOtherArea(pickArea, info.WorkAgv, "车");
                                if (!ValidateCargoOwner(info, info.WorkAgv)) break;
                                if (!UpdateAgvSize(info, true)) break;
                                info.Status = TaskStatus.Picked;
                                PointPickupCompleted(info);
                                if (info.Status == TaskStatus.NeedsReview) break;
                                Tools.trace($"[取货完成] AGV={info.WorkAgv.Name}, 取货位={info.FromMark}, 等待申请卸货巷道={info.DropPocketKey}");
                            }
                            break;

                        case TaskStatus.Picked:
                            // 下游未落实时保留取货锁，停在取货位。
                            if (!Arrived(info, info.FromMark) || !DropReady(info)) break;
                            if (info.SamePocket)
                                MoveStage(info, info.ToMark, "drop", TaskStatus.GoDrop);
                            else if (info.FromMark == info.PickEntranceMark)
                            {
                                ReleaseLock(info, true);
                                MoveToDrop(info);
                            }
                            else
                                MoveStage(info, info.PickEntranceMark, TaskStatus.GoPickExit);
                            break;

                        case TaskStatus.GoPickExit:
                            if (Arrived(info, info.PickEntranceMark))
                            {
                                ReleaseLock(info, true);
                                MoveToDrop(info);
                            }
                            break;

                        case TaskStatus.GoDropCheckpoint:
                            if (Arrived(info, info.CheckpointMark) && DropReady(info) && AcquireRoad(info))
                                EnterDropPocket(info);
                            break;

                        case TaskStatus.GoDropEntrance:
                            // 到达入口与入口动作完成不是同一时刻，先只确认到达，再由 InitPosition 单独等待完成反馈。
                            if (Arrived(info, info.DropEntranceMark))
                            {
                                info.Status = TaskStatus.InitPosition;
                                info.StateTime = DateTime.Now;
                                Tools.trace($"[入口重定位] AGV={info.WorkAgv.Name}, 已到达卸货巷道入口 {info.DropEntranceMark}，等待重定位完成");
                            }
                            break;

                        case TaskStatus.InitPosition:
                            if (StationActionFinished(info) && DropReady(info))
                            {
                                MoveStage(info, info.ToMark, "drop", TaskStatus.GoDrop);
                                if (info.Status == TaskStatus.GoDrop)
                                    ReleaseRoad(info, "重定位完成，卸货导航已受理");
                            }

                            break;

                        case TaskStatus.GoDrop:
                            if (Arrived(info, info.ToMark))
                            {
                                if (info.ToMark != info.DropEntranceMark)
                                    ReleaseRoad(info, "到达巷道内卸货位");
                                info.Status = TaskStatus.Dropping;
                                info.StateTime = DateTime.Now;
                            }
                            break;

                        case TaskStatus.Dropping:
                            if (StationActionFinished(info))
                            {
                                if (!CheckPointDropoff(info, true)) break;
                                var toStation = API.GetStation(info.ToMark);
                                var dropArea = GetStationCargoArea(toStation, out var dropAreaError);
                                if (dropArea == null)
                                {
                                    WaitReason(info, $"卸货位 {info.ToMark}：{dropAreaError}");
                                    break;
                                }
                                info.WorkAgv.MoveToOtherArea("车", toStation, dropArea);
                                if (!ValidateCargoOwner(info, toStation)) break;
                                if (!UpdateAgvSize(info, false)) break;
                                ReleaseRoad(info, "入口卸货完成，已空载");
                                info.Status = TaskStatus.Dropped;
                                PointDropoffCompleted(info);
                                if (!info.PointAction.HasValue || info.PointDropCompleted) info.DropCapacityReserved = false;


                            }
                            break;

                        case TaskStatus.Dropped:
                            if (info.WorkAgv == null || !info.WorkAgv.IsFree()) break;
                            if (Arrived(info, info.DropEntranceMark) && !string.IsNullOrEmpty(info.DropEntranceMark))
                                ContinueOrPark(info);
                            else if (!string.IsNullOrEmpty(info.DropEntranceMark) &&
                                NavigateBusiness(info.WorkAgv, info.DropEntranceMark))
                            {
                                info.Status = TaskStatus.GoDropExit;
                                info.StateTime = DateTime.Now;
                                info.LastWaitReason = null;
                            }
                            else
                            {
                                info.Status = TaskStatus.NeedsReview;
                                WaitReason(info, "卸货巷道入口缺失或返回入口的导航未受理，需现场核对");
                            }
                            break;

                        case TaskStatus.GoDropExit:
                            if (Arrived(info, info.DropEntranceMark))
                                ContinueOrPark(info);
                            break;

                        case TaskStatus.GoHome:
                            if (!parkingTrips.ContainsKey(info.WorkAgv) && info.WorkAgv.IsFree() &&
                                parkingLanes.Any(l => l.Slots.Contains(ParkingPosition(info.WorkAgv))))
                            {
                                ReleaseRoad(info, "已确认停车完成");
                                info.Status = TaskStatus.Finished;
                            }
                            break;

                        case TaskStatus.GoParkingExit:
                            if (Arrived(info, info.ParkingExitMark))
                                FinishParkingExit(info);
                            break;
                    }
                }
                catch (Exception ex) when (info.PointAction.HasValue)
                {
                    ReviewPointExecution(info, "执行反馈或指令结果不确定，保留资源待核对：" + ex.Message);
                }
                catch (Exception ex) when (ex is InvalidOperationException || info.OccupyingRegion01Road && !(ex is ThreadInterruptedException))
                {
                    info.Status = TaskStatus.NeedsReview;
                    WaitReason(info, "保留资源待核对：" + ex.Message);
                }
                UpdateAgvView(info);
            }

            foreach (var clearanceBatchId in PendingClearanceBatches.Keys.ToList())
            {
                // 清障组按完成依赖激活下一步；暂时不可用时保留队列重试。
                ActivateNextClearanceTask(clearanceBatchId);
            }

            SyncCargoBatchProgress();
            DispatchPointToPoint();
            DispatchCargoBatch();

        }

        // 调用方持有 cargoBatchSync，续单派发期间标记从区域01入口出发的车辆。
        IAgv region01Departure;
        // 没有可接任务时直接回家，旧巷道锁保持到车辆驶出巷道或交接给下一段任务。
        void ContinueOrPark(TaskInfo previous)
        {
            var agv = previous.WorkAgv;
            if (agv == null || !agv.IsFree()) return;

            // 仅在本临界区内暂时释放车辆占用和并行名额，不释放旧巷道锁。
            previous.Status = TaskStatus.Finished;
            try
            {
                if (TrafficRegion(previous.ToMark) == "区域01") region01Departure = agv;
                foreach (var id in PendingClearanceBatches.Keys.ToList())
                    ActivateNextClearanceTask(id);

                foreach (var next in TaskInfos.Where(t => t.Status == TaskStatus.None &&
                    t.TaskType != TaskTypeEnum.移动任务).ToList())
                {
                    if (!ValidateExpectedCargo(next) || !ValidateBatchPickStation(next)) continue;
                    AssignAgv(next, agv);
                    if (TaskInfos.Any(t => t != previous && t.WorkAgv == agv &&
                        t.Status != TaskStatus.Finished)) break;
                }

                if (!TaskInfos.Any(t => t != previous && t.WorkAgv == agv &&
                    t.Status != TaskStatus.Finished))
                    DispatchPointToPoint(agv);

                if (!TaskInfos.Any(t => t != previous && t.WorkAgv == agv &&
                    t.Status != TaskStatus.Finished))
                    DispatchCargoBatch(agv);

                var assigned = TaskInfos.FirstOrDefault(t => t != previous &&
                    t.WorkAgv == agv && t.Status != TaskStatus.Finished);
                if (assigned != null)
                {
                    if (assigned.Status == TaskStatus.NeedsReview)
                    {
                        previous.Status = TaskStatus.NeedsReview;
                        WaitReason(previous, "续单派车结果不确定，保留原巷道锁，需现场核对");
                        return;
                    }
                    // 取货锁正常流程已在驶出取货巷道时释放；同巷道取卸时取货锁与卸货锁同键，须保留。
                    if (previous.LockPickPocketKey != previous.LockDropPocketKey)
                        ReleaseLock(previous, true);
                    // 卸货巷道锁不在此处释放：交接给下一段任务，等它到达取货巷道入口再解锁。
                    assigned.PendingDropLockTask = previous;
                    previous.LastWaitReason = null;
                    UpdateAgvView(assigned);
                    Tools.trace($"[连续取货] AGV={agv.Name}, 下一取货位={assigned.FromMark}，卸货巷道锁交接至到达取货巷道入口时释放");
                    return;
                }

                // 没有可接任务则从卸货巷道入口回家，确认驶出后再释放卸货巷道锁。
                previous.Status = TaskStatus.Dropped;
                if (region01Departure == agv && !AcquireRoad(previous)) return;
                if (TryPark(agv))
                {
                    if (previous.LockPickPocketKey != previous.LockDropPocketKey)
                        ReleaseLock(previous, true);
                    if (!string.IsNullOrEmpty(previous.LockDropPocketKey))
                        pendingExitLockReleases.Add((previous, previous.LockDropPocketKey));
                    previous.Status = TaskStatus.GoHome;
                    previous.LastWaitReason = null;
                }
                else
                {
                    ReleaseRoad(previous, "停车暂不可用，仍在巷道入口");
                    WaitReason(previous, "没有可接取货任务且停车暂不可用，原地等待停车位");
                }
            }
            catch (Exception ex)
            {
                previous.Status = TaskStatus.NeedsReview;
                foreach (var next in TaskInfos.Where(t => t != previous &&
                    t.WorkAgv == agv && t.Status != TaskStatus.Finished))
                {
                    next.Status = TaskStatus.NeedsReview;
                    next.LastWaitReason = "续单派车结果不确定，需核对：" + ex.Message;
                }
                WaitReason(previous, "卸货完成后的续单结果不确定，保留原巷道锁，需核对：" + ex.Message);
            }
            finally { region01Departure = null; }
        }



        // 朝向子分类名称与货物区域名称一致，每个库位只允许匹配一个朝向。
        string GetStationCargoArea(IStation station, out string error)
        {
            error = null;
            if (station == null)
            {
                error = "找不到站点，无法确定货物区域";
                return null;
            }

            if (stationCargoAreas.TryGetValue(station.Mark, out var area)) return area;
            if (!stationCargoAreaErrors.TryGetValue(station.Mark, out error))
                error = "站点不在有效车库货位配置中";
            return null;
        }

        void AssignMoveAgv(TaskInfo info)
        {
            var toStation = API.GetStation(info.ToMark);
            if (toStation == null) return;

            var availableAgvs = API.按条件找一些Agv(a =>
                    a.IsFree() && CanLeaveParking(a) &&
                    !TaskInfos.Any(t => t.WorkAgv == a && t.Status != TaskStatus.Finished));

            var agv = string.IsNullOrWhiteSpace(info.RequestedAgv) || info.RequestedAgv == "00"
                ? availableAgvs
                    .OrderBy(a => API.Dist(a.View.KeyPoint, toStation.View.KeyPoint))
                    .ThenBy(a => a.Name)
                    .FirstOrDefault()
                : availableAgvs.FirstOrDefault(a => a.Name == info.RequestedAgv);
            if (agv == null) return;

            info.WorkAgv = agv;
            StartFromParking(info, info.ToMark, TaskStatus.GoMove);
        }

        void AssignAgv(TaskInfo info, IAgv preferredAgv = null)
        {
            var fromStation = API.GetStation(info.FromMark);
            if (fromStation == null) return;
            if (!PrepareEntrances(info) || !info.DropCapacityReserved || !OwnsLock(info, info.LockPickPocketKey)) return;

            var agv = FindCargoAgv(info, preferredAgv);
            if (agv == null)
            {
                WaitReason(info, "等待可用车辆");
                return;
            }

            info.WorkAgv = agv;
            StartFromParking(info, info.PickEntranceMark, TaskStatus.GoPickEntrance);
        }

        IAgv FindCargoAgv(TaskInfo info, IAgv preferredAgv = null)
        {
            var fromStation = API.GetStation(info.FromMark);
            if (fromStation == null) return null;
            var availableAgvs = API.按条件找一些Agv(a =>
                    (preferredAgv == null || a == preferredAgv) &&
                    a.IsFree() && CanLeaveParking(a) &&
                    !TaskInfos.Any(t => t.WorkAgv == a && t.Status != TaskStatus.Finished));

            return string.IsNullOrWhiteSpace(info.RequestedAgv) || info.RequestedAgv == "00"
                ? availableAgvs
                    .OrderBy(a => API.Dist(a.View.KeyPoint, fromStation.View.KeyPoint))
                    .ThenBy(a => a.Name)
                    .FirstOrDefault()
                : availableAgvs.FirstOrDefault(a => a.Name == info.RequestedAgv);
        }

        readonly Dictionary<IAgv, (bool PrivateSize, double Width, double Height)> initialAgvSizes =
            new Dictionary<IAgv, (bool PrivateSize, double Width, double Height)>();

        void CaptureInitialAgvSizes()
        {
            foreach (var vehicle in API.Agvs)
                if (vehicle is Agv agv && !initialAgvSizes.ContainsKey(agv))
                    initialAgvSizes.Add(agv, (agv.UsePrivateSize, agv.Width, agv.Height));
        }

        bool UpdateAgvSize(TaskInfo info, bool loaded)
        {
            try
            {
                var vehicle = info.WorkAgv;
                var width = vehicle.GetValue<double>("变更后宽度");
                var length = vehicle.GetValue<double>("变更后长度");
                if (width == 0 && length == 0) return true;
                if (vehicle is not Agv agv || !initialAgvSizes.TryGetValue(vehicle, out var initial))
                    throw new InvalidOperationException("未记录车辆初始尺寸");
                if (width <= 0 || length <= 0 || !double.IsFinite(width) || !double.IsFinite(length))
                    throw new InvalidOperationException($"满载尺寸无效：宽={width} 长={length}");

                var before = agv.View.KeyPoint;
                try
                {
                    agv.UsePrivateSize = true;
                    vehicle.Width = loaded ? width : initial.Width;
                    vehicle.Height = loaded ? length : initial.Height;
                    agv.UsePrivateSize = loaded || initial.PrivateSize;
                }
                finally
                {
                    if (SimulateStationActions)
                    {
                        var afterResize = agv.View.KeyPoint;
                        var dx = before.X - afterResize.X;
                        var dy = before.Y - afterResize.Y;
                        if (Math.Abs(dx) > 0.000001 || Math.Abs(dy) > 0.000001)
                        {
                            var position = agv.View.Position;
                            agv.View.Position = new Point(position.X + dx, position.Y + dy);
                        }
                    }
                }

                var after = agv.View.KeyPoint;
                Tools.trace($"[AGV尺寸] AGV={agv.Name} 载货={loaded} 长={vehicle.Height} 宽={vehicle.Width} " +
                    $"定位点=({before.X:F6},{before.Y:F6})→({after.X:F6},{after.Y:F6})");
                return true;
            }
            catch (Exception ex) when (!(ex is ThreadInterruptedException))
            {
                info.Status = TaskStatus.NeedsReview;
                WaitReason(info, $"AGV尺寸切换失败：{ex.Message}");
                return false;
            }
        }

        bool Arrived(TaskInfo info, string mark)
        {
            return info.WorkAgv != null &&
                   info.WorkAgv.IsFree() &&
                   info.WorkAgv.API.On == mark;
        }

        // 实机只认动作完成反馈，不以延时兜底；新动作的反馈复位由VDA对接层负责。
        // 完成反馈还需匹配本次下发的站点动作类型，避免沿用上一动作遗留的 FINISHED 结果。
        bool StationActionFinished(TaskInfo info)
        {
            if (info.WorkAgv == null) return false;
            if (completedStationActions.Contains(info)) return true;
            if (SimulateStationActions) return StateTimeout(info);
            var action = info.WorkAgv.GetValue<string>("staAction");
            return info.WorkAgv.GetValue<string>("ActionState") == "FINISHED" &&
                   info.WorkAgv.GetValue<string>("ActionType") == action;
        }
        bool StateTimeout(TaskInfo info)
        {
            return (DateTime.Now - info.StateTime).TotalSeconds >= PickDropDelay;
        }

        const double LaneLockReleaseDelaySeconds = 1;

        readonly List<(DateTime Due, Action Release)> delayedLockReleases = new List<(DateTime, Action)>();

        void DelayLockRelease(Action release)
        {
            delayedLockReleases.Add((DateTime.UtcNow.AddSeconds(LaneLockReleaseDelaySeconds), release));
        }

        void UpdateDelayedLockReleases()
        {
            var now = DateTime.UtcNow;
            foreach (var pending in delayedLockReleases.Where(p => p.Due <= now).ToList())
            {
                delayedLockReleases.Remove(pending);
                pending.Release();
            }
        }

        // 直接从卸货位离开的任务仍停在巷道内，只有确认驶出该巷道后才登记延迟释放。
        readonly List<(TaskInfo Info, string Key)> pendingExitLockReleases = new List<(TaskInfo, string)>();

        void UpdateExitLockReleases()
        {
            foreach (var pending in pendingExitLockReleases.ToList())
            {
                var agv = pending.Info.WorkAgv;
                // 途中 On 可能为空或提前指向目标点，只在车辆停稳且不在本巷道站点时才视为驶出。
                if (agv == null || !agv.IsFree()) continue;
                var on = agv.API.On;
                if (string.IsNullOrEmpty(on)) continue;
                var pocket = GetCargoPocket(pending.Key);
                if (pocket != null && pocket.Stations.Any(s => s.Mark == on)) continue;
                pendingExitLockReleases.Remove(pending);
                if (pending.Info.LockDropPocketKey != pending.Key) continue;
                Tools.trace($"[巷道释放] AGV={agv.Name}, 已驶出卸货巷道 {pending.Key}，停在站点 {on}");
                ReleaseLock(pending.Info, false);
                // 同巷道取卸时取货锁与卸货锁同键，随卸货锁一并清空。
                if (pending.Info.LockPickPocketKey == pending.Key) pending.Info.LockPickPocketKey = null;
            }
        }

        void WaitReason(TaskInfo info, string reason)
        {
            if (info.LastWaitReason != reason)
            {
                Tools.trace($"[搬运等待] 取货位 {info.FromMark} → 卸货位 {info.ToMark ?? "待分配"}：{reason}");
                info.LastWaitReason = reason;
            }
        }

        bool PrepareEntrances(TaskInfo info)
        {
            var pick = GetCargoPocket(GetStationPocketKey(info.FromMark));
            var drop = GetCargoPocket(!string.IsNullOrEmpty(info.DropPocketKey)
                ? info.DropPocketKey : GetStationPocketKey(info.ToMark));
            if (pick == null || drop == null)
            {
                WaitReason(info, "找不到取卸货巷道或入口分类，不派车");
                return false;
            }
            if (pick.Error != null || drop.Error != null)
            {
                WaitReason(info, pick.Error ?? drop.Error);
                return false;
            }
            info.PickEntranceMark = pick.Entrance;
            info.DropEntranceMark = drop.Entrance;
            info.SamePocket = pick.Key == drop.Key;
            return true;
        }

        bool OwnsLock(TaskInfo info, string key)
        {
            return !string.IsNullOrEmpty(key) && PocketLocks.TryGetValue(key, out var owner) &&
                object.ReferenceEquals(owner, info);
        }

        List<IStation> DropSlots(TaskInfo info, bool afterPick = false)
        {
            var pocket = GetCargoPocket(info.DropPocketKey);
            if (pocket == null || pocket.Error != null) return new List<IStation>();
            return pocket.Slots.AsEnumerable().Reverse().TakeWhile(s => s.IsEmpty() ||
                (afterPick && s.Mark == info.FromMark && GetStationPocketKey(info.FromMark) == info.DropPocketKey))
                .Reverse().ToList();
        }

        // 只查询不预留：目标巷道当前还能分配多少件（可进入空位减去在途预留）。
        // 用于派车前比较各目标巷道余量，不产生临时预留，也不写等待原因。
        int AvailableDropCount(string key)
        {
            var probe = new TaskInfo { DropPocketKey = key, DynamicDrop = true };
            var slots = DropSlots(probe);
            var reserved = TaskInfos.Count(t => t.DropCapacityReserved && t.DropPocketKey == key);
            return Math.Max(0, slots.Count - reserved);
        }

        bool ReserveDropCapacity(TaskInfo info)
        {
            if (string.IsNullOrEmpty(info.DropPocketKey))
                info.DropPocketKey = GetStationPocketKey(info.ToMark);
            // 点到点同巷道预留按取货后的状态计算，DropReady 仍按真实占用检查。
            var slots = DropSlots(info, afterPick: string.IsNullOrEmpty(info.CargoItemId));
            var reserved = TaskInfos.Where(t => !object.ReferenceEquals(t, info) && t.DropCapacityReserved && t.DropPocketKey == info.DropPocketKey).ToList();
            if (slots.Count <= reserved.Count || (!info.DynamicDrop &&
                (!slots.Any(s => s.Mark == info.ToMark) || reserved.Any(t => !t.DynamicDrop && t.ToMark == info.ToMark))))
            {
                WaitReason(info, "目标巷道容量不足或指定货位不可用，暂不派车");
                return false;
            }
            info.DropCapacityReserved = true;
            return true;
        }

        bool DropReady(TaskInfo info)
        {
            if (!CheckPointDropoff(info, false)) return false;
            var key = info.DropPocketKey;
            if (string.IsNullOrEmpty(key) || !info.DropCapacityReserved) return false;
            if (PocketLocks.TryGetValue(key, out var owner) && !object.ReferenceEquals(owner, info))
            {
                WaitReason(info, $"车辆 {info.WorkAgv?.Name} 已取货，等待车辆 {owner.WorkAgv?.Name} 释放目标巷道（标识 {key}）；当前停在取货位 {info.FromMark}");
                return false;
            }
            var slots = DropSlots(info);
            var target = string.IsNullOrEmpty(info.ToMark) ? null : API.GetStation(info.ToMark);
            if (info.DynamicDrop && !OwnsLock(info, key))
            {
                var fixedMarks = new HashSet<string>(TaskInfos.Where(t => !object.ReferenceEquals(t, info) && t.DropCapacityReserved && !t.DynamicDrop).Select(t => t.ToMark));
                // 不可先放到固定预留货位外侧，把固定任务堵在深处。
                target = slots.TakeWhile(s => !fixedMarks.Contains(s.Mark)).FirstOrDefault();
            }
            if (target == null || !slots.Any(s => s.Mark == target.Mark))
            {
                WaitReason(info, "没有可进入的卸货位，保留取货锁并原地等待");
                return false;
            }
            if (!OwnsLock(info, key))
            {
                PocketLocks[key] = info;
                info.LockDropPocketKey = key;
                info.ToMark = target.Mark;
                Tools.trace($"[卸货准入] AGV={info.WorkAgv?.Name}, 取货={info.FromMark}, 巷道={key}, 确定卸货位={info.ToMark}");
            }
            info.LastWaitReason = null;
            return true;
        }

        void MoveStage(TaskInfo info, string mark, string action, TaskStatus status)
        {
            // 下发动作前检查软件记录；动作完成后只同步货物归属并核对同步结果。
            if (action == "pick" && !CheckPointPickup(info)) return;
            if (action == "drop" && !CheckPointDropoff(info, true)) return;
            if (action == "pick" && (!ValidateExpectedCargo(info) || !ValidateBatchPickStation(info))) return;
            if (action == "drop" && !ValidateCargoOwner(info, info.WorkAgv)) return;
            info.WorkAgv.SetValue("staID", mark);
            info.WorkAgv.SetValue("staAction", action);
            MoveStage(info, mark, status);
        }

        bool AcquireRoad(TaskInfo info)
        {
            if (info.OccupyingRegion01Road) return true;
            var owner = TaskInfos.FirstOrDefault(t => t.OccupyingRegion01Road);
            if (owner != null)
            {
                WaitReason(info, $"区域01公共道路由 {owner.WorkAgv?.Name} 占用");
                return false;
            }
            info.OccupyingRegion01Road = true;
            Tools.trace($"[区域01道路] AGV={info.WorkAgv.Name} 获得通行权，当前站={info.WorkAgv.API.On}");
            return true;
        }

        void ReleaseRoad(TaskInfo info, string reason)
        {
            if (!info.OccupyingRegion01Road) return;
            info.OccupyingRegion01Road = false;
            Tools.trace($"[区域01道路] AGV={info.WorkAgv.Name} 释放：{reason}");
        }

        void MoveToDrop(TaskInfo info)
        {
            if (TrafficRegion(info.ToMark) != "区域01" || TrafficRegion(info.FromMark) == "区域01")
            {
                EnterDropPocket(info);
                return;
            }
            info.CheckpointMark = TrafficCheckpoint("区域01");
            MoveStage(info, info.CheckpointMark, TaskStatus.GoDropCheckpoint);
        }

        // 入口（最外侧库位）及入口往内第一个库位直接下发 drop；更深处库位仍先做入口检测。
        // 实机 detectObject 完成后车辆会自动前移到下一坐标，入口往内第二个库位再走
        // detectObject → 导航会与自动前移叠加，因此与入口库位一样直接 drop。
        void EnterDropPocket(TaskInfo info)
        {
            if (DirectDropFromEntrance(info))
                MoveStage(info, info.ToMark, "drop", TaskStatus.GoDrop);
            else
                MoveStage(info, info.DropEntranceMark, "detectObject", TaskStatus.GoDropEntrance);
        }

        // 判断卸货位是否紧邻入口：入口库位本身，或入口往内第一个库位（Slots 深处→入口排列时的倒数第二位）。
        bool DirectDropFromEntrance(TaskInfo info)
        {
            if (info.ToMark == info.DropEntranceMark) return true;
            var pocket = GetCargoPocket(info.DropPocketKey);
            return pocket != null && pocket.Slots.Count >= 2 &&
                info.ToMark == pocket.Slots[pocket.Slots.Count - 2].Mark;
        }

        // 单纯移动只下发目的地，不设置站点动作。
        void MoveStage(TaskInfo info, string mark, TaskStatus status)
        {
            // 覆盖普通派车、续单及停车出库恢复，不重复向入口库位下发普通移动。
            if (status == TaskStatus.GoPickEntrance && mark == info.FromMark)
            {
                MoveStage(info, mark, "pick", TaskStatus.GoPick);
                return;
            }
            completedStationActions.Remove(info);
            if (info.OccupyingRegion01Road || status == TaskStatus.GoDropCheckpoint)
            {
                var checkpoint = status == TaskStatus.GoDropCheckpoint || status == TaskStatus.GoPickCheckpoint;
                if (!(checkpoint && Arrived(info, mark)) && !NavigateBusiness(info.WorkAgv, mark))
                    throw new InvalidOperationException($"导航未受理，目标站={mark}");
            }
            else NavigateBusiness(info.WorkAgv, mark);
            info.Status = status;
            info.LastWaitReason = null;
            info.StateTime = DateTime.Now;
            // 批量任务由任务进度日志统一展示，避免同一阶段重复打印。
            if (string.IsNullOrEmpty(info.CargoItemId))
                Tools.trace($"[搬运阶段] 车辆 {info.WorkAgv.Name}｜{CargoStageText(status)}｜前往站点 {mark}");
        }

        void ReleaseLock(TaskInfo info, bool pick)
        {
            var key = pick ? info.LockPickPocketKey : info.LockDropPocketKey;
            if (OwnsLock(info, key))
            {
                var exitMark = info.WorkAgv.API.On;
                DelayLockRelease(() =>
                {
                    // 延迟期间仍由原任务持锁；只释放原任务的锁。
                    if (!OwnsLock(info, key)) return;
                    PocketLocks.Remove(key);
                    Tools.trace($"[巷道延迟释放] AGV={info.WorkAgv.Name}, 确认出口={exitMark}, 巷道Key={key}");
                });
            }
            if (pick) info.LockPickPocketKey = null;
            else info.LockDropPocketKey = null;
        }

        // 连续作业交接：本段任务到达取货巷道入口后，释放上一段任务仍持有的卸货巷道锁。
        void RecyclePendingDropLock(TaskInfo info)
        {
            var pending = info.PendingDropLockTask;
            if (pending == null) return;
            info.PendingDropLockTask = null;
            // 同巷道取卸时取货锁与卸货锁同键，随卸货锁一并清空引用。
            var samePocket = !string.IsNullOrEmpty(pending.LockPickPocketKey) &&
                pending.LockPickPocketKey == pending.LockDropPocketKey;
            Tools.trace($"[巷道锁交接] AGV={info.WorkAgv?.Name}, 到达取货巷道入口={info.PickEntranceMark}，释放上一段卸货巷道锁={pending.LockDropPocketKey}");
            ReleaseLock(pending, false);
            if (samePocket) pending.LockPickPocketKey = null;
        }

        void UpdateAgvView(TaskInfo info)
        {
            if (info.WorkAgv == null) return;
            // 旧步骤已完成并续单时，不能清空新步骤刚写入的车辆状态。
            if (info.Status == TaskStatus.Finished && TaskInfos.Any(t => t != info &&
                t.WorkAgv == info.WorkAgv && t.Status != TaskStatus.Finished)) return;

            info.WorkAgv.SetValue("状态", info.Status == TaskStatus.Finished ? "" : info.Status.ToString());
            info.WorkAgv.SetValue("任务类型", info.Status == TaskStatus.Finished ? "" : info.TaskType.ToString());
        }


    }
}

