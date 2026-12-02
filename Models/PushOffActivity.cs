using System;
using System.Collections.Generic;
using System.Linq;
using WienerNeustadtSimulation.Engine;
using WienerNeustadtSimulation.Infrastructure;
using WienerNeustadtSimulation.Entities;
using WienerNeustadtSimulation.Control;
using WienerNeustadtSimulation.Output;

namespace WienerNeustadtSimulation.Models
{
    public class PushOffActivity : Activity
    {
        // Push-off crew [4]: 1 uncoupler (decoupling rod / lever) + 1 switch
        // shunter. (Was 3.) See Models/ProcessTimes.cs.
        public override int RequiredWorkers => ProcessTimes.PushOffWorkers;
        // Normal push-off: false — the loco is carried over from ITP via
        // AllocatedLocoIds. Residual push-off (cuts that had to wait on the
        // arrival track for a classification track, see ResidualWagonGroupIds):
        // true — the ITP loco has long gone, so a shunting loco is requested
        // and the push-off only commences once it has arrived.
        public override bool RequiresLocomotive => _needsOwnLoco;
        private readonly bool _needsOwnLoco;
        public override double BaseSecondsPerMeter => 8.0;

        // True for a residual push-off (see above). Used for logging.
        public bool IsResidual => _needsOwnLoco;

        // BUG FIX (Dec 2026) for the "skipped wagon groups" issue: a cut whose
        // destination gets no classification track at push time is no longer
        // dropped from the simulation. It stays on the arrival track; its WG ids
        // are collected here in train order, and ArrivalCU starts a residual
        // push-off for them once a classification track frees up.
        public List<string> ResidualWagonGroupIds { get; } = new List<string>();

        // The loco finishes its job when the push-off is complete and must go back to the pool.
        public override bool LocoStaysWithEntity => false;

        // Workers are released individually: each one starts walking back and is immediately
        // available for dispatch to the next waiting request.
        public override bool WorkersReleasedIndividually => true;

        public List<string> WagonGroupIds { get; set; }

        // ---------------------------------------------------------------------
        // Push-off drive distance model (see [20] in Other files/Documentation.txt)
        //
        // A real push-off drive runs in two legs that meet at the single
        // decoupling point (infrastructure node 172):
        //   1. arrival track  -> decoupling point   (depends on where the
        //      train came from; keyed by this.Location = arrival track id)
        //   2. decoupling point -> classification track (depends on the
        //      destination track resolved per sub-drive)
        // Total push-off drive distance = leg1 + leg2. Both legs are exact
        // Euclidean polyline lengths summed from the UTM node coordinates in
        // Infrastructure_WienerNeustadt_V20.json (validated: reconstructing
        // stored TrackSegment.Length from the same coords matches to < 0.5 m).
        // ---------------------------------------------------------------------

        // Leg 1: arrival track id -> decoupling point (node 172), meters.
        private static readonly Dictionary<string, double> ArrivalToDecouplingMeters =
            new Dictionary<string, double>
            {
                { "703", 193.03 }, { "705", 193.03 }, { "707", 165.50 },
                { "709", 139.11 }, { "711", 111.74 }, { "713", 84.51 },
                { "715", 57.70 },  { "717", 29.68 },  { "719", 35.20 },
                { "721", 104.62 }, { "723", 131.97 }, { "725", 158.84 },
                { "727", 186.20 }, { "729", 277.92 }, { "731", 277.92 },
            };

        // Leg 2: decoupling point (node 172) -> classification track id, meters.
        private static readonly Dictionary<string, double> DecouplingToClassMeters =
            new Dictionary<string, double>
            {
                { "605", 212.40 }, { "607", 185.37 }, { "609", 157.84 },
                { "611", 131.32 }, { "613", 104.40 }, { "615", 76.89 },
                { "617", 106.08 }, { "619", 266.93 }, { "621", 266.93 },
                { "623", 219.02 }, { "625", 284.72 }, { "627", 257.39 },
                { "629", 257.39 },
            };

        // Fallbacks (~ median of each leg) so an unknown track id never
        // produces a zero-distance push or crashes the sim.
        private const double FALLBACK_ARRIVAL_LEG_M = 139.0;
        private const double FALLBACK_CLASS_LEG_M = 212.0;

        // Shunting locomotive speed while pushing a cut of wagons in a flat
        // shunting yard. Real flat-yard shunting is controlled to ~10-15 km/h
        // (dropping to ~5 km/h only for the final coupling approach). We use
        // the cautious end, 10 km/h = 166.67 m/min, for the push move.
        // (Previously 15 km/h = 250 m/min; before that an unrealistic
        // 20 m/min ~ 1.2 km/h walking pace.)
        private const double PUSH_SPEED_M_PER_MIN = 166.67; // 10 km/h

        // Length penalty for the push-off drive, kept small so path distance
        // stays the dominant factor (matches [18]/[20]). IMPORTANT: this is
        // applied to the length of the WAGON-GROUP CUT being pushed in this
        // sub-drive (group.TotalLength), NOT the whole inbound train — each
        // sub-drive only propels the consecutive same-destination group that
        // is decoupled at the decoupling point.
        private const double PUSH_LENGTH_PENALTY_S_PER_M = 0.2;

        private List<WagonGroupPush> _pushGroups = new List<WagonGroupPush>();
        private int _completedPushes = 0;   // groups handled (pushed or left waiting)
        private int _drivesExecuted = 0;    // groups actually driven to a track
        private readonly SimulationEngine _engine;
        private readonly Dictionary<string, WagonGroupDto> _wagonGroupData;
        private readonly ClassificationControlUnit _classificationControl;

        // Late-binding resolver supplied by ArrivalCU. Called per sub-push so a
        // destination committed to an OBT after sort time gets routed to a
        // fresh classification track instead of stacking onto the now-committed
        // one. Returns null if no free track is available — the affected
        // sub-push is then logged and skipped.
        private readonly Func<string, Track?> _resolveTrackForDestination;

        public PushOffActivity(
            string trainId,
            double trainLength,
            List<string> wagonGroupIds,
            string fromLocation,
            string area,
            DateTime requestedAt,
            SimulationEngine engine,
            Dictionary<string, WagonGroupDto> wagonGroupData,
            ClassificationControlUnit classificationControl,
            Func<string, Track?> resolveTrackForDestination,
            bool needsOwnLoco = false)
            : base("PushOff", trainId, trainLength, fromLocation, area, "ArrivalCU", requestedAt)
        {
            _needsOwnLoco = needsOwnLoco;
            WagonGroupIds = wagonGroupIds ?? new List<string>();
            _engine = engine;
            _wagonGroupData = wagonGroupData;
            _classificationControl = classificationControl;
            _resolveTrackForDestination = resolveTrackForDestination
                ?? throw new ArgumentNullException(nameof(resolveTrackForDestination));
        }

        public void CommencePushOff()
        {
            MarkCommenced(_engine.Now);

            // "initialized" is already printed by the base Activity constructor.
            // Only print "Commence" here.
            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | PushOff: Commence {ActivityId}");

            // Group BY DESTINATION NAME, not by track. Tracks are resolved
            // late, per sub-push, in ExecuteNextPush — see _resolveTrackForDestination.
            _pushGroups = GroupConsecutiveWagonsByDestination();

            SimulationLogger.Instance.LogTrainEvent(EntityId, "PushOffStarted", _engine.Now, $"{_pushGroups.Count} groups");

            ExecuteNextPush();
        }

        private void ExecuteNextPush()
        {
            if (_completedPushes >= _pushGroups.Count)
            {
                CompletePushOff();
                return;
            }

            var group = _pushGroups[_completedPushes];
            string combinedId = string.Join("+", group.WagonGroupIds);

            // Late-bind the destination track at this exact moment. If the
            // destination was committed to an OBT since sort time (or since
            // the previous sub-push of this same activity), the resolver
            // returns a fresh classification track instead of the committed
            // one. This is the key invariant the user wants: don't push new
            // WGs onto a track that is already forming an outgoing train.
            var destinationTrack = _resolveTrackForDestination(group.DestinationName);
            if (destinationTrack == null)
            {
                // No free classification track: the cut stays on the arrival
                // track and waits (residual) instead of being dropped.
                // MODELLING ASSUMPTION: the remaining cuts behind it can still
                // be pushed in this push-off (the crew sets the waiting cut
                // aside on the arrival track); no extra time is charged for that.
                Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | PushOff: no classification track for destination '{group.DestinationName}' — cut [{combinedId}] stays on arrival track {Location} and waits");
                foreach (var wgId in group.WagonGroupIds)
                {
                    ResidualWagonGroupIds.Add(wgId);
                    SimulationLogger.Instance.LogWagonGroupEvent(wgId, "WaitingForClassificationTrack", _engine.Now, group.DestinationName);
                }
                _completedPushes++;
                ExecuteNextPush();
                return;
            }
            group.DestinationTrack = destinationTrack;

            var driveActivity = new DrivingActivity(
                activityType: "PushOffDrive",
                entityId: combinedId,
                entityLength: group.TotalLength,
                location: destinationTrack.RealLifeID,
                area: destinationTrack.Area,
                controlUnit: "PushOff",
                requestedAt: _engine.Now,
                speed: PUSH_SPEED_M_PER_MIN
            );

            driveActivity.AllocatedLocoIds.AddRange(this.AllocatedLocoIds);

            if (driveActivity.AllocatedLocoIds.Count > 0)
                driveActivity.RecordLocoArrival(driveActivity.AllocatedLocoIds[0], _engine.Now);

            // Distance = arrival-track->decoupling leg + decoupling->dest-track leg.
            // this.Location is the arrival track id (fromLocation); the dest
            // classification track is resolved above for this sub-drive.
            double arrivalLeg = ArrivalToDecouplingMeters.TryGetValue(this.Location, out var aLeg)
                ? aLeg
                : FALLBACK_ARRIVAL_LEG_M;
            double classLeg = DecouplingToClassMeters.TryGetValue(destinationTrack.RealLifeID, out var cLeg)
                ? cLeg
                : FALLBACK_CLASS_LEG_M;
            double distanceMeters = arrivalLeg + classLeg;
            // Duration = travel time over the two-leg distance, plus a small
            // length penalty for the cut being pushed (group.TotalLength only,
            // not the whole train — see PUSH_LENGTH_PENALTY_S_PER_M).
            // Random-number key for this cut (CRN): its first wagon group, which
            // is the same physical cut in every scenario.
            string cutKey = group.WagonGroupIds[0];

            var driveDuration = driveActivity.CalculateDrivingDuration(distanceMeters)
                + TimeSpan.FromSeconds(group.TotalLength * PUSH_LENGTH_PENALTY_S_PER_M);
            // Stochastic mode: × DRIVE factor. Deterministic: unchanged.
            driveDuration = ProcessTimes.Sample(ProcessKey.PUSHOFF_DRIVE, driveDuration, cutKey);

            // Uncoupling at the decoupling point (see Models/ProcessTimes.cs):
            //   Base:  0 s — bracket lifted off with the decoupling rod while moving [4]
            //   DAC 4: 7.5 s — a person steps in and pulls the lever [1]
            //   DAC 5: 0 s — uncoupled remotely [1][5]
            double uncouplingSeconds = ProcessTimes.Sample(ProcessKey.PUSHOFF_UNCOUPLING,
                ProcessTimes.PushOffUncouplingS, cutKey);

            // Route switching: one penalty per zigzag, i.e. for every push-off
            // drive except the first (number of drives − 1 in total).
            // (Counts drives actually made, so a cut left waiting on the arrival
            // track does not add a zigzag. Identical to the old behaviour when
            // no cut waits.)
            double switchingSeconds = _drivesExecuted > 0
                ? ProcessTimes.Sample(ProcessKey.PUSHOFF_ROUTE_SWITCHING, ProcessTimes.PushOffRouteSwitchingS, cutKey)
                : 0.0;

            var pushDuration = driveDuration + TimeSpan.FromSeconds(uncouplingSeconds + switchingSeconds);

            driveActivity.MarkCommenced(_engine.Now);
            driveActivity.ScheduledCompletionAt = _engine.Now.Add(pushDuration);

            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | PushOff drive: {distanceMeters:F0}m {pushDuration.TotalSeconds:F0}s (drive {driveDuration.TotalSeconds:F0}s + uncouple {uncouplingSeconds:F0}s + switch {switchingSeconds:F0}s), {EntityId} ({group.DestinationName}) to track {destinationTrack.RealLifeID}");
            SimulationLogger.Instance.LogWagonGroupEvent(combinedId, "PushingToTrack", _engine.Now, destinationTrack.RealLifeID);
            _drivesExecuted++;

            _engine.Schedule(
                _engine.Now.Add(pushDuration),
                () => OnPushCompleted(group, driveActivity),
                $"PushComplete-{ActivityId}-{_completedPushes}"
            );
        }

        private void OnPushCompleted(WagonGroupPush group, DrivingActivity driveActivity)
        {
            driveActivity.MarkCompleted(_engine.Now);

            // This sub-drive pushed ONE cut — a maximal run of consecutive
            // same-destination wagon groups (a "group of wagon groups" / WGG)
            // that were never uncoupled from one another in the inbound train.
            // Build all the WagonGroup entities for the cut, then hand the whole
            // cut to ClassificationCU as a single unit, so it gets ONE Securing
            // (empty track) or ONE Coupling-to-the-standing-rake (occupied track)
            // instead of a spurious per-member SEC/COP chain. See [30] in
            // Other files/Documentation.txt.
            var cutWagonGroups = new List<WagonGroup>();
            foreach (var wgId in group.WagonGroupIds)
            {
                if (!_wagonGroupData.ContainsKey(wgId))
                {
                    Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | PushOff: WARNING - wagon group {wgId} not found in data");
                    continue;
                }

                var wgData = _wagonGroupData[wgId];

                var wagonGroup = new WagonGroup(
                    id: wgId,
                    length: wgData.Length ?? 0,
                    destination: wgData.Destination ?? "Unknown",
                    // Carry the wagon ids through so OutboundTrain.TotalWagonCount
                    // is correct (OBTP inspection is per wagon).
                    wagonIds: wgData.WagonIds != null ? new List<string>(wgData.WagonIds) : new List<string>()
                );

                wagonGroup.CurrentTrackId = group.DestinationTrack.RealLifeID;
                wagonGroup.CurrentArea = group.DestinationTrack.Area;
                wagonGroup.ArrivedAt = _engine.Now;

                group.DestinationTrack.CurrentOccupancies.Add(wgId);

                // Keep the per-WG EntityCreated event so the visualizer still
                // draws each wagon group standalone on the track.
                SimulationLogger.Instance.LogWagonGroupEvent(wgId, "EntityCreated", _engine.Now, group.DestinationTrack.RealLifeID);

                cutWagonGroups.Add(wagonGroup);
            }

            if (cutWagonGroups.Count > 0)
                _classificationControl.HandleWagonGroupCutArrival(cutWagonGroups, group.DestinationTrack, _engine.Now);

            _completedPushes++;
            ExecuteNextPush();
        }

        private void CompletePushOff()
        {
            MarkCompleted(_engine.Now);

            Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | PushOff: DONE '{ActivityId}' - train {EntityId} dismantled");
            SimulationLogger.Instance.LogTrainEvent(EntityId, "PushOffComplete", _engine.Now);

            OnCompleted?.Invoke(this);
        }

        // Group consecutive WGs by destination NAME (not by track). Tracks are
        // bound later, in ExecuteNextPush, via _resolveTrackForDestination — so
        // a destination that gets committed to an OBT mid-PushOff produces a
        // brand-new track for any subsequent group of the same destination.
        //
        // WGs without a known destination (no entry in _wagonGroupData or empty
        // Destination) are skipped here so they don't create a phantom group.
        private List<WagonGroupPush> GroupConsecutiveWagonsByDestination()
        {
            var groups = new List<WagonGroupPush>();
            if (WagonGroupIds.Count == 0) return groups;

            WagonGroupPush? currentGroup = null;

            foreach (var wgId in WagonGroupIds)
            {
                var destinationName = GetWagonGroupDestination(wgId);
                if (string.IsNullOrEmpty(destinationName))
                {
                    Console.WriteLine($"{_engine.Now:dd/MM/yyyy-HH:mm:ss.ff} | PushOff: WARNING - wagon group {wgId} has no destination, skipping");
                    continue;
                }

                if (currentGroup != null && currentGroup.DestinationName == destinationName)
                {
                    currentGroup.WagonGroupIds.Add(wgId);
                    currentGroup.TotalLength += GetWagonGroupLength(wgId);
                }
                else
                {
                    if (currentGroup != null) groups.Add(currentGroup);
                    currentGroup = new WagonGroupPush
                    {
                        DestinationName = destinationName,
                        WagonGroupIds = new List<string> { wgId },
                        TotalLength = GetWagonGroupLength(wgId)
                    };
                }
            }

            if (currentGroup != null) groups.Add(currentGroup);
            return groups;
        }

        private double GetWagonGroupLength(string wagonGroupId)
        {
            if (_wagonGroupData.ContainsKey(wagonGroupId))
                return _wagonGroupData[wagonGroupId].Length ?? 0;
            return 0;
        }

        private string GetWagonGroupDestination(string wagonGroupId)
        {
            if (_wagonGroupData.ContainsKey(wagonGroupId))
                return _wagonGroupData[wagonGroupId].Destination ?? string.Empty;
            return string.Empty;
        }

        private class WagonGroupPush
        {
            // Set at grouping time. Stable for the lifetime of the group.
            public string DestinationName { get; set; } = string.Empty;
            // Set late, in ExecuteNextPush, via _resolveTrackForDestination.
            // May resolve to a different track for each group of the same
            // destination if an OBT was committed in between.
            public Track DestinationTrack { get; set; } = null!;
            public List<string> WagonGroupIds { get; set; } = new List<string>();
            public double TotalLength { get; set; }
        }
    }
}
