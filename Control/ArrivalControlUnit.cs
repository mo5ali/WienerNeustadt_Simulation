using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WienerNeustadtSimulation.Engine;
using WienerNeustadtSimulation.Entities;
using WienerNeustadtSimulation.Infrastructure;
using WienerNeustadtSimulation.Models;
using WienerNeustadtSimulation.Output;

namespace WienerNeustadtSimulation.Control
{
    public class ArrivalControlUnit
    {
        private readonly SimulationEngine _engine;
        private readonly ClassificationControlUnit _classificationControl;
        private readonly ResourceControlUnit _resourceControl;

        private readonly Queue<Train> _entryQueue;
        private readonly List<Track> _arrivalTracks;
        private readonly Dictionary<string, DateTime> _entryTimes;

        private readonly Dictionary<string, Track> _destinationToTrackMap;
        private readonly List<Track> _classificationTracks;
        private readonly Dictionary<string, WagonGroupDto> _wagonGroupData;
        private readonly Dictionary<string, DateTime> _arrivalTrackEntryTimes;

        private readonly Dictionary<string, Dictionary<string, Track>> _trainWagonGroupMaps;

        // Number of separation joints per inbound train, computed once after
        // RunSortingMethod and consumed by RequestTrainPreparation when it
        // constructs the ITP activity. A "joint" is a coupling/decoupling
        // point between two consecutive same-destination cuts — so a train
        // sorted into 3 cuts (e.g. Vienna|Vienna|Graz|Graz|Linz) has
        // 3 cuts − 1 = 2 joints. Captures the worker effort of preparing
        // the train for sorting (more cuts = more places to detach).
        private readonly Dictionary<string, int> _trainSeparationJoints = new();

        // Wagon groups left on an arrival track because no classification track
        // was free at push time (bug fix for the old "skipped WG" behaviour).
        // One entry per train, FIFO. A residual push-off is started for an
        // entry once a classification track frees up (see
        // OnClassificationTrackFreed / TryStartResidualPushOffs).
        private class ResidualCut
        {
            public Train Train = null!;
            public Track ArrivalTrack = null!;
            public List<string> WagonGroupIds = new();
            public DateTime WaitingSince;
            public bool PushOffRequested;
        }
        private readonly List<ResidualCut> _residuals = new();

        // Number of WGs currently waiting on arrival tracks (for the console summary).
        public int WaitingResidualWagonGroups => _residuals.Sum(r => r.WagonGroupIds.Count);

        public ArrivalControlUnit(
            SimulationEngine engine,
            ClassificationControlUnit classificationControl,
            ResourceControlUnit resourceControl,
            List<Track> arrivalTracks,
            List<Track> classificationTracks,
            Dictionary<string, WagonGroupDto> wagonGroupData)
        {
            _engine = engine;
            _classificationControl = classificationControl;
            _resourceControl = resourceControl;

            _arrivalTracks = arrivalTracks;
            _classificationTracks = classificationTracks;
            _wagonGroupData = wagonGroupData;

            _entryQueue = new Queue<Train>();
            _entryTimes = new Dictionary<string, DateTime>();
            _destinationToTrackMap = new Dictionary<string, Track>();
            _arrivalTrackEntryTimes = new Dictionary<string, DateTime>();

            _trainWagonGroupMaps = new Dictionary<string, Dictionary<string, Track>>();
        }

        public void HandleTrainArrival(TrainDto trainDto, DateTime simTimeUtc)
        {
            var train = CreateTrainEntity(trainDto);
            _entryQueue.Enqueue(train);
            _entryTimes[train.ID] = simTimeUtc;

            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | Train {train.ID} queued at entry. Queue length: {_entryQueue.Count}");
            SimulationLogger.Instance.LogTrainEvent(
                train.ID,
                "Entry",
                _engine.Now,
                details: BuildTrainDetails(trainDto, _wagonGroupData)
);

            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: handling train {train.ID} of length {train.Length} meters");

            TryAssignArrivalTrack(train, alreadyWaiting: false);
        }

        // Sim-time poll interval used when a train can't yet be given a free
        // arrival track. We re-attempt assignment on the engine Now + this many
        // seconds later, instead of blocking — see TryAssignArrivalTrack.
        private const int ARRIVAL_TRACK_RETRY_SECONDS = 30;

        // Attempts to give `train` a free arrival track. On success it reserves
        // the track, drops the train from the entry queue, and starts the
        // arrival drive. On failure (every long-enough arrival track is occupied
        // or reserved) it logs the wait once and RE-SCHEDULES itself on the
        // engine ARRIVAL_TRACK_RETRY_SECONDS of SIM time later.
        //
        // This replaces the old `while (...) Thread.Sleep(30000)` busy-wait,
        // which blocked the single-threaded DES on the real wall clock: under
        // any arrival-track contention that would have frozen the whole
        // simulation, because no other event — including the PushOff completion
        // that frees a track — could run while the handler slept. Polling in sim
        // time is deterministic; an event-driven variant could instead re-run
        // this from the arrival-track release site (RequestPushOff's OnCompleted)
        // at the cost of extra wiring.
        private void TryAssignArrivalTrack(Train train, bool alreadyWaiting)
        {
            // Capacity check (ignores occupancy): is ANY arrival track even long
            // enough for this train? If not, it can never be placed — that's a
            // data/capacity error, not a transient wait, so abandon it instead of
            // rescheduling forever (which would keep the engine's event list
            // non-empty and prevent the run from terminating).
            bool anyLongEnough = _arrivalTracks.Any(
                t => t.Designation == "Arrival" && t.Length >= train.Length);
            if (!anyLongEnough)
            {
                Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: ERROR — no arrival track is long enough for train {train.ID} ({train.Length:F0}m); abandoning it");
                SimulationLogger.Instance.LogTrainEvent(train.ID, "ArrivalTrackUnavailable", _engine.Now, $"{train.Length:F0}m exceeds every arrival track");
                RemoveFromEntryQueue(train);
                return;
            }

            Track assignedTrack = null;
            foreach (var track in _arrivalTracks)
            {
                if (track.Length >= train.Length && track.Designation == "Arrival"
                    && track.CurrentOccupancies.Count == 0 && track.Reserved == false)
                {
                    assignedTrack = track;
                    track.Reserved = true;
                    Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: train {train.ID} assigned arrival track {track.RealLifeID}");
                    SimulationLogger.Instance.LogTrainEvent(train.ID, "AssignedArrivalTrack", _engine.Now, assignedTrack.RealLifeID);
                    break;
                }
            }

            if (assignedTrack == null)
            {
                if (!alreadyWaiting)
                {
                    Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: no arrival track currently available for train {train.ID} — waiting (re-checking every {ARRIVAL_TRACK_RETRY_SECONDS}s sim time)");
                    train.Status = "waiting for arrival track";
                }
                _engine.Schedule(
                    _engine.Now.AddSeconds(ARRIVAL_TRACK_RETRY_SECONDS),
                    () => TryAssignArrivalTrack(train, alreadyWaiting: true),
                    $"RetryArrivalTrack-{train.ID}"
                );
                return;
            }

            RemoveFromEntryQueue(train);
            StartArrivalDrive(train, assignedTrack);
        }

        // Remove a specific train from the entry queue. Assignment order can
        // differ from arrival order (trains need different track lengths), so we
        // can't just Dequeue the front — filter the queue down to everything
        // except this train.
        private void RemoveFromEntryQueue(Train train)
        {
            if (!_entryQueue.Contains(train)) return;
            var remaining = _entryQueue.Where(t => t.ID != train.ID).ToList();
            _entryQueue.Clear();
            foreach (var t in remaining) _entryQueue.Enqueue(t);
        }

        // Builds and fires the ArrivalDrive for a train that has just been given
        // an arrival track. Extracted verbatim from the old HandleTrainArrival
        // tail so the drive / sort / ITP-request flow is unchanged.
        private void StartArrivalDrive(Train train, Track assignedTrack)
        {
            var driveActivity = new ArrivalDriveActivity(
                engine: _engine,
                trainId: train.ID,
                arrivalTrackId: assignedTrack.RealLifeID,
                area: assignedTrack.Area,
                controlUnit: "ArrivalCU",
                requestedAt: _engine.Now,
                // Train length feeds the small length-penalty term in
                // CalculateFixedDuration; per-track distance is the big weight.
                trainLength: train.Length
            );

            var driveTime = driveActivity.CalculateFixedDuration();

            // Submitted is now emitted automatically by the Activity constructor.
            // Commencement + completion go through the base-class helpers so the
            // canonical Started / Completed rows are logged identically to every
            // other activity type.
            driveActivity.OnReadyToCommence = _ =>
            {
                driveActivity.MarkCommenced(_engine.Now);
                _engine.Schedule(
                    _engine.Now.Add(driveTime),
                    () =>
                    {
                        driveActivity.MarkCompleted(_engine.Now);
                        assignedTrack.CurrentOccupancies.Add(train.ID);
                        SimulationLogger.Instance.LogTrainEvent(train.ID, "ArrivedArrivalTrack", _engine.Now, assignedTrack.RealLifeID);
                        var wagonGroupToTrackMap = RunSortingMethod(train);
                        _trainWagonGroupMaps[train.ID] = wagonGroupToTrackMap;
                        int joints = ComputeSeparationJoints(train);
                        _trainSeparationJoints[train.ID] = joints;
                        Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: train {train.ID} has {joints} separation joint(s) (drives ITP duration)");
                        RequestTrainPreparation(train, assignedTrack);
                    },
                    $"ArrivalDriveComplete-{train.ID}"
                );
            };

            // No resources needed — commence immediately
            driveActivity.OnReadyToCommence?.Invoke(null);
        }
        static string BuildTrainDetails(TrainDto t, Dictionary<string, WagonGroupDto> wagonGroupData)
        {
            var wgIds = t.WagonGroupIds ?? new List<string>();

            double totalLen = 0;
            var wgs = new List<string>();

            foreach (var wgId in wgIds)
            {
                if (!wagonGroupData.TryGetValue(wgId, out var wg) || wg == null)
                {
                    wgs.Add($"{wgId}:0:Unknown");
                    continue;
                }

                var len = wg.Length ?? 0;
                totalLen += len;
                var dest = (wg.Destination ?? "Unknown").Replace(":", "").Replace(",", "");

                wgs.Add($"{wgId}:{len.ToString(CultureInfo.InvariantCulture)}:{dest}");
            }

            return $"trainId={t.ID}|length={totalLen.ToString(CultureInfo.InvariantCulture)}|wgIds={string.Join(",", wgIds)}|wgs={string.Join(",", wgs)}";
        }
        private Train CreateTrainEntity(TrainDto trainDto)
        {
            double calculatedLength = 0;
            if (trainDto.WagonGroupIds != null)
            {
                foreach (var wgId in trainDto.WagonGroupIds)
                {
                    if (_wagonGroupData.ContainsKey(wgId))
                        calculatedLength += _wagonGroupData[wgId].Length ?? 0;
                }
            }

            var train = new Train(trainDto.ID ?? "00000", calculatedLength)
            {
                WagonGroupIds = trainDto.WagonGroupIds ?? new List<string>(),
                HasLoco = trainDto.HasLoco ?? false,
                LocomotiveId = trainDto.LocomotiveId ?? string.Empty,
                Status = trainDto.Status ?? string.Empty,
                Designation = trainDto.Designation ?? "Inbound"
            };

            if (DateTime.TryParse(trainDto.Time, out var parsedTime))
                train.Time = parsedTime;

            return train;
        }

        // Called by ClassificationCU (via the DestinationCommittedToOutbound event)
        // when an OutboundTrain is created on the destination's currently-mapped
        // classification track. Releases the destination → track binding so the
        // very next WG of this destination triggers a fresh track assignment in
        // RunSortingMethod, instead of being routed onto a track that's already
        // committed to an in-progress OBT.
        //
        // The previously-mapped track stays Reserved + occupied by the OBT until
        // its DEPD completes; ClassificationCU.CompleteDepartureDrive unreserves
        // it at that point so it can be reused by any destination later.
        public void ReleaseDestinationMapping(string destination)
        {
            if (string.IsNullOrEmpty(destination)) return;
            if (!_destinationToTrackMap.ContainsKey(destination)) return;

            var releasedTrackId = _destinationToTrackMap[destination].RealLifeID;
            _destinationToTrackMap.Remove(destination);

            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: destination '{destination}' released from track {releasedTrackId} (OBT committed) — next {destination} WG will be sorted to a new track");
        }

        // Resolves the *current* classification track for a destination at the
        // moment a PushOffActivity sub-drive is about to fire — i.e. late
        // binding instead of relying on the sort-time wagonGroupToTrackMap
        // (which can be stale: if an OBT was committed on the previously-mapped
        // track between sort time and push time, ReleaseDestinationMapping
        // dropped the binding and the stale map would otherwise keep pushing
        // new WGs onto the now-OBT-committed track).
        //
        // Behaviour:
        //   - destination still mapped → return the mapped track unchanged.
        //   - destination not mapped (released by ReleaseDestinationMapping) →
        //     pick a free + unreserved classification track, reserve it,
        //     register the mapping, and return it.
        //   - no free track available → return null. Caller is expected to log
        //     and skip the affected sub-push.
        public Track? ResolveTrackForDestination(string destination)
        {
            if (string.IsNullOrEmpty(destination)) return null;

            if (_destinationToTrackMap.TryGetValue(destination, out var existing))
                return existing;

            Track? freshTrack = null;
            foreach (var track in _classificationTracks)
            {
                if (track.CurrentOccupancies.Count == 0 && track.Reserved == false)
                {
                    freshTrack = track;
                    track.Reserved = true;
                    break;
                }
            }

            if (freshTrack == null)
            {
                Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: ERROR — no free classification track for destination '{destination}' at PushOff time");
                return null;
            }

            _destinationToTrackMap[destination] = freshTrack;
            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: destination '{destination}' re-assigned to track {freshTrack.RealLifeID} at PushOff time (previous track committed to OBT)");
            return freshTrack;
        }

        // Number of separation joints required during ITP, equal to (number
        // of consecutive same-destination WG cuts) − 1. A train all going to
        // one destination has 1 cut and 0 joints; alternating destinations
        // produce one joint per transition. Workers in real life prepare
        // each joint (loosen couplings, brake lines) before push-off, so
        // joints drive ITP work time — see ManipulationActivity duration
        // formula for ITP. WGs with no resolvable destination are skipped
        // here, mirroring how RunSortingMethod treats them.
        private int ComputeSeparationJoints(Train train)
        {
            int cuts = 0;
            string? lastDest = null;
            foreach (var wgId in train.WagonGroupIds)
            {
                if (!_wagonGroupData.TryGetValue(wgId, out var wg) || wg == null) continue;
                var dest = wg.Destination;
                if (string.IsNullOrEmpty(dest)) continue;
                if (dest != lastDest)
                {
                    cuts++;
                    lastDest = dest;
                }
            }
            return Math.Max(0, cuts - 1);
        }

        private Dictionary<string, Track> RunSortingMethod(Train train)
        {
            var wagonGroupToTrackMap = new Dictionary<string, Track>();
            var sortingOutputs = new List<string>();  // Collect all sorting assignments

            foreach (var wgId in train.WagonGroupIds)
            {
                if (!_wagonGroupData.ContainsKey(wgId))
                {
                    Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | SORTING: WARNING - wagon group {wgId} not found");
                    continue;
                }

                var wgData = _wagonGroupData[wgId];
                var destination = wgData.Destination;

                if (string.IsNullOrEmpty(destination))
                {
                    Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | SORTING: WARNING - wagon group {wgId} has no destination");
                    continue;
                }

                bool isNewAssignment = false;

                if (!_destinationToTrackMap.ContainsKey(destination))
                {
                    Track? classificationTrack = null;

                    foreach (var track in _classificationTracks)
                    {
                        if (track.CurrentOccupancies.Count == 0 && track.Reserved == false)
                        {
                            classificationTrack = track;
                            track.Reserved = true;
                            break;
                        }
                    }

                    // No free classification track exists right now. The WG is
                    // NOT dropped any more (bug fix Dec 2026): it stays in the
                    // push-off list, and PushOffActivity resolves its track
                    // again at push time (late binding). If there is still no
                    // track then, the cut waits on the arrival track and gets a
                    // residual push-off once a classification track frees up.
                    // The ClassificationTrackUnavailable event is kept as an
                    // informational marker (sort-time shortage).
                    if (classificationTrack == null)
                    {
                        Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | SORTING: no free classification track for destination '{destination}' yet; WG {wgId} of train {train.ID} is re-checked at push-off time");
                        SimulationLogger.Instance.LogTrainEvent(train.ID, "ClassificationTrackUnavailable", _engine.Now, $"{destination} (wg={wgId})");
                        sortingOutputs.Add($"[{wgId} → {destination} → UNASSIGNED]");
                        continue; // skip this WG, don't write a null into the map
                    }

                    _destinationToTrackMap[destination] = classificationTrack;
                    SimulationLogger.Instance.LogTrainEvent(train.ID, "ClassificationTrackAssigned", _engine.Now, $"{destination} -> {classificationTrack.RealLifeID}");

                    isNewAssignment = true;  // Mark as new
                }

                var assignedTrack = _destinationToTrackMap[destination];
                wagonGroupToTrackMap[wgId] = assignedTrack;

                // Build sorting output with asterisks for new assignments
                string trackDisplay = isNewAssignment ? $"*{assignedTrack.RealLifeID}*" : assignedTrack.RealLifeID;
                sortingOutputs.Add($"[{wgId} → {destination} → {trackDisplay}]");
            }

            // Print consolidated sorting line
            if (sortingOutputs.Count > 0)
            {
                Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | SORTING: {string.Join(" ", sortingOutputs)}");
            }

            return wagonGroupToTrackMap;
        }

        private void RequestTrainPreparation(Train train, Track arrivalTrack)
        {
            int joints = _trainSeparationJoints.TryGetValue(train.ID, out var j) ? j : 0;
            var prepActivity = new ManipulationActivity(
                activityType: "IncomingTrainPreparation",
                entityId: train.ID,
                entityLength: train.Length,
                location: arrivalTrack.RealLifeID,
                area: arrivalTrack.Area,
                controlUnit: "ArrivalCU",
                requestedAt: _engine.Now,
                separationJoints: joints
            );

            var resourceRequest = new ResourceRequest(
                activity: prepActivity,
                workers: prepActivity.RequiredWorkers,
                loco: prepActivity.RequiresLocomotive,
                time: _engine.Now,
                controlUnit: "ArrivalCU"
            );

            _resourceControl.SubmitRequest(resourceRequest);
            SimulationLogger.Instance.LogTrainEvent(train.ID, "PreparationRequested", _engine.Now);

            prepActivity.OnReadyToCommence = _ =>
            {
                CommenceAndScheduleActivity(train, arrivalTrack, prepActivity);
            };
        }

        private void CommenceAndScheduleActivity(Train train, Track arrivalTrack, Activity activity)
        {
            var allocatedWorkers = _resourceControl.GetWorkersByIds(activity.AllocatedWorkerIds);
            var workerMultipliers = new Dictionary<string, double>();
            foreach (var worker in allocatedWorkers)
                workerMultipliers[worker.Id] = _resourceControl.GetWorkerTimeMultiplierForActivity(worker, activity.ActivityType);

            // Duration must be computed BEFORE MarkCommenced so the Started log carries
            // the calculated duration / worker multiplier.
            var duration = activity.CalculateDuration(workerMultipliers);

            activity.MarkCommenced(_engine.Now);

            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: Commence '{activity.ActivityId}'");
            SimulationLogger.Instance.LogTrainEvent(train.ID, "PreparationStarted", _engine.Now);
            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: length={activity.EntityLength:F1}m joints={(activity as ManipulationActivity)?.SeparationJoints ?? 0} avgMult={activity.AverageWorkerMultiplier:F2} dur={duration.TotalMinutes:F1}min");

            _engine.Schedule(
                _engine.Now.Add(duration),
                () => CompleteActivity(train, arrivalTrack, activity),
                $"ActivityComplete-{activity.ActivityId}"
            );
        }

        private void CompleteActivity(Train train, Track arrivalTrack, Activity activity)
        {
            activity.MarkCompleted(_engine.Now);

            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: DONE '{activity.ActivityId}' for train {train.ID}");

            if (activity.ActivityType == "IncomingTrainPreparation")
            {
                // Uniform release:
                //   ManipulationActivity (ITP): LocoStaysWithEntity=true  → loco kept in AllocatedLocoIds for hand-off ✓
                //                               WorkersReleasedIndividually=false → workers batch-returned ✓
                _resourceControl.Release(activity);

                RequestPushOff(train, arrivalTrack, activity);
                SimulationLogger.Instance.LogTrainEvent(train.ID, "PreparationComplete", _engine.Now);
            }
            else
            {
                _resourceControl.Release(activity);
            }
        }

        private void RequestPushOff(Train train, Track arrivalTrack, Activity itpActivity)
        {
            // All WGs of the train go into the push-off (bug fix Dec 2026: WGs
            // that found no classification track at sort time are no longer
            // dropped here). Tracks are resolved per cut at push time; a cut
            // that still finds no track stays on the arrival track as a
            // residual (see PushOffActivity.ResidualWagonGroupIds).
            var unassignedAtSort = _trainWagonGroupMaps.TryGetValue(train.ID, out var map)
                ? train.WagonGroupIds.Where(id => !map.ContainsKey(id)).ToList()
                : new List<string>();
            if (unassignedAtSort.Count > 0)
                Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: PushOff for train {train.ID} includes WGs without a sort-time track [{string.Join(",", unassignedAtSort)}] — resolved again at push time");

            // If not a single cut can get a classification track right now (no
            // destination of this train is mapped and no track is free), a
            // push-off would claim crew + passage track and move nothing. The
            // whole train then waits on the arrival track as a residual
            // instead, and the ITP loco goes back to the shunting pool.
            bool anyCutHasTrack = train.WagonGroupIds.Any(id =>
                    _wagonGroupData.TryGetValue(id, out var wgd) && !string.IsNullOrEmpty(wgd?.Destination)
                    && _destinationToTrackMap.ContainsKey(wgd!.Destination!))
                || _classificationTracks.Any(t => t.CurrentOccupancies.Count == 0 && !t.Reserved);
            if (!anyCutHasTrack)
            {
                foreach (var locoId in itpActivity.AllocatedLocoIds)
                    _resourceControl.ReturnLoco(locoId);
                itpActivity.AllocatedLocoIds.Clear();

                var waiting = train.WagonGroupIds
                    .Where(id => _wagonGroupData.TryGetValue(id, out var wgd) && !string.IsNullOrEmpty(wgd?.Destination))
                    .ToList();
                foreach (var wgId in waiting)
                    SimulationLogger.Instance.LogWagonGroupEvent(wgId, "WaitingForClassificationTrack", _engine.Now, _wagonGroupData[wgId].Destination ?? "");
                _residuals.Add(new ResidualCut
                {
                    Train = train,
                    ArrivalTrack = arrivalTrack,
                    WagonGroupIds = waiting,
                    WaitingSince = _engine.Now,
                });
                SimulationLogger.Instance.LogTrainEvent(train.ID, "WaitingForClassificationTrack", _engine.Now,
                    $"{waiting.Count} WGs: {string.Join(",", waiting)}");
                Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: train {train.ID}: no classification track for any cut — whole train ({waiting.Count} WG(s)) waits on arrival track {arrivalTrack.RealLifeID}");
                return;
            }

            // Hand over the loco that stayed allocated on the ITP activity.
            // LocoStaysWithEntity=true on ManipulationActivity(ITP) guaranteed
            // Release() left AllocatedLocoIds intact for exactly this hand-off.
            SubmitPushOff(train, arrivalTrack, train.WagonGroupIds.ToList(),
                          handedOverLocoIds: itpActivity.AllocatedLocoIds);
        }

        // Builds, wires and submits one push-off. Used for the normal push-off
        // (loco handed over from ITP) and for residual push-offs (cuts that had
        // to wait for a classification track; handedOverLocoIds == null → a
        // shunting loco is requested from the pool).
        private void SubmitPushOff(Train train, Track arrivalTrack, List<string> wagonGroupIds,
                                   List<string>? handedOverLocoIds)
        {
            bool isResidual = handedOverLocoIds == null;

            var pushOffActivity = new PushOffActivity(
                trainId: train.ID,
                trainLength: train.Length,
                wagonGroupIds: wagonGroupIds,
                fromLocation: arrivalTrack.RealLifeID,
                area: arrivalTrack.Area,
                requestedAt: _engine.Now,
                engine: _engine,
                wagonGroupData: _wagonGroupData,
                classificationControl: _classificationControl,
                // Late-binding resolver: PushOffActivity calls this for each
                // sub-drive so a destination committed to an OBT mid-PushOff
                // (or between sort time and push time) reroutes new WGs to a
                // fresh track instead of piling onto the now-committed one.
                resolveTrackForDestination: ResolveTrackForDestination,
                needsOwnLoco: isResidual
            );

            if (!isResidual)
                pushOffActivity.AllocatedLocoIds.AddRange(handedOverLocoIds!);

            var resourceRequest = new ResourceRequest(
                activity: pushOffActivity,
                workers: pushOffActivity.RequiredWorkers,
                // Normal push-off: loco already assigned above.
                // Residual push-off: needs a shunting loco from the pool.
                loco: isResidual,
                time: _engine.Now,
                controlUnit: "ArrivalCU"
            );

            // Attach both callbacks BEFORE submitting: if nothing has to
            // travel (0 push-off workers, loco already handed over from ITP),
            // ResourceCU commences the activity inside SubmitRequest.
            pushOffActivity.OnReadyToCommence = _ =>
            {
                pushOffActivity.CommencePushOff();
            };

            pushOffActivity.OnCompleted = _ =>
            {
                // Uniform release:
                //   PushOffActivity: LocoStaysWithEntity=false          → loco returned to pool ✓
                //                    WorkersReleasedIndividually=true   → each worker dispatched alone ✓
                _resourceControl.Release(pushOffActivity);
                SimulationLogger.Instance.LogTrainEvent(train.ID, "PushOffComplete", _engine.Now);

                if (pushOffActivity.ResidualWagonGroupIds.Count > 0)
                {
                    // Some cuts are still waiting for a classification track:
                    // the train's remainder keeps the arrival track occupied.
                    _residuals.Add(new ResidualCut
                    {
                        Train = train,
                        ArrivalTrack = arrivalTrack,
                        WagonGroupIds = pushOffActivity.ResidualWagonGroupIds.ToList(),
                        WaitingSince = _engine.Now,
                    });
                    SimulationLogger.Instance.LogTrainEvent(train.ID, "WaitingForClassificationTrack", _engine.Now,
                        $"{pushOffActivity.ResidualWagonGroupIds.Count} WGs: {string.Join(",", pushOffActivity.ResidualWagonGroupIds)}");
                    Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: train {train.ID}: {pushOffActivity.ResidualWagonGroupIds.Count} WG(s) wait on arrival track {arrivalTrack.RealLifeID} for a classification track");
                    return;
                }

                arrivalTrack.CurrentOccupancies.Remove(train.ID);
                arrivalTrack.Reserved = false;
                SimulationLogger.Instance.LogTrainEvent(train.ID, "ExitedSystem", _engine.Now);
                Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: train {train.ID} fully processed and removed from system");
            };

            _resourceControl.SubmitRequest(resourceRequest);
            SimulationLogger.Instance.LogTrainEvent(train.ID, isResidual ? "ResidualPushOffRequested" : "PushOffRequested", _engine.Now);
        }

        // Called by ClassificationCU whenever a classification track becomes
        // free (outbound train departed). Starts residual push-offs.
        public void OnClassificationTrackFreed(string trackId)
        {
            TryStartResidualPushOffs();
        }

        // FIFO over waiting residuals. A residual is released when its first
        // cut can get a track: either its destination is already mapped to a
        // classification track, or a free track exists — in which case the
        // free track is RESERVED for that destination right now (dispatcher
        // assigns the track). Without the reservation, the residual push-off
        // waits for a shunting loco + crew, a newly arriving train's sort takes
        // the track in the meantime, and the push-off moves nothing.
        private void TryStartResidualPushOffs()
        {
            foreach (var r in _residuals.ToList())
            {
                if (r.PushOffRequested) continue;
                var firstDest = _wagonGroupData.TryGetValue(r.WagonGroupIds[0], out var wg) ? wg.Destination ?? "" : "";
                if (!_destinationToTrackMap.ContainsKey(firstDest)
                    && !_classificationTracks.Any(t => t.CurrentOccupancies.Count == 0 && !t.Reserved))
                    continue;   // still no track for this destination
                // Maps the destination to a free track and reserves it (or
                // returns the already-mapped track).
                ResolveTrackForDestination(firstDest);

                r.PushOffRequested = true;
                _residuals.Remove(r);
                Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | ArrivalCU: classification track available — residual push-off for train {r.Train.ID} ({r.WagonGroupIds.Count} WG(s), waited {(_engine.Now - r.WaitingSince).TotalMinutes:F0} min)");
                SubmitPushOff(r.Train, r.ArrivalTrack, r.WagonGroupIds, handedOverLocoIds: null);
            }
        }
    }
}
