using System;
using System.Collections.Generic;
using System.Linq;

namespace WienerNeustadtSimulation.Models
{
    public class ManipulationActivity : Activity
    {
        // ITP duration formula (V4 process-time table, values in Models/ProcessTimes.cs):
        //
        //   duration_s = (handover_flag + joints × langmachen) × avgWorkerMultiplier
        //              + inspection
        //
        //   handover_flag = 180 s (ASSUMPTION)
        //   langmachen    = 30 s per separation joint [1][2][3]; 0 s with DAC 4
        //   inspection    = 2 × train length ÷ 0.5 m/s (both sides, visual
        //                   inspection speed) [4][7]; GANTRY: train length ÷
        //                   gantry pass speed
        //
        // The worker multiplier scales the hands-on parts only; the inspection
        // walk runs at the fixed visual-inspection speed from [7].
        // Separation joints = consecutive same-destination cuts − 1, computed
        // in ArrivalControlUnit after RunSortingMethod.
        public override int RequiredWorkers => ActivityType == "IncomingTrainPreparation"
            ? ProcessTimes.ItpWorkers
            : GetRequiredWorkersForType(ActivityType);
        public override bool RequiresLocomotive => GetRequiresLocomotiveForType(ActivityType);
        public override double BaseSecondsPerMeter => GetBaseSecondsPerMeterForType(ActivityType);

        // IncomingTrainPreparation allocates the loco that then stays for the PushOff.
        // All other manipulation activities have no loco.
        public override bool LocoStaysWithEntity => ActivityType == "IncomingTrainPreparation";

        // Workers are always returned as a batch for manipulation activities.
        public override bool WorkersReleasedIndividually => false;

        // Number of separation joints the upcoming sort/push will require.
        // Only meaningful for IncomingTrainPreparation; computed in
        // ArrivalControlUnit right after RunSortingMethod (= consecutive
        // same-destination cuts − 1) and passed in at construction time.
        // The ITP duration formula in CalculateDuration (task #24) uses it
        // as the main driver of work time.
        public int SeparationJoints { get; }

        public ManipulationActivity(
            string activityType,
            string entityId,
            double entityLength,
            string location,
            string area,
            string controlUnit,
            DateTime requestedAt,
            int separationJoints = 0)
            : base(activityType, entityId, entityLength, location, area, controlUnit, requestedAt,
                   // Surface the joint count in the Submitted-event details so
                   // analytics can verify it without re-deriving from sort output.
                   extraDetails: activityType == "IncomingTrainPreparation"
                                 ? $"joints={separationJoints}"
                                 : null)
        {
            SeparationJoints = separationJoints;
        }

        // Override for IncomingTrainPreparation: drive duration off the
        // separation-joint count instead of the generic
        // length × BaseSecondsPerMeter × worker_multiplier formula every
        // other manipulation type uses. Everything else (Securing, Coupling,
        // Uncoupling, PushOff) keeps the base-class formula via the
        // fall-through to base.CalculateDuration.
        public override TimeSpan CalculateDuration(Dictionary<string, double> workerMultipliers)
        {
            if (ActivityType != "IncomingTrainPreparation")
                return base.CalculateDuration(workerMultipliers);

            AverageWorkerMultiplier = ProcessTimes.AverageMultiplier(AllocatedWorkerIds, workerMultipliers);

            // Hands-on parts (handover + Langmachen), scaled by worker skill.
            // Stochastic mode: one MANUAL factor each for the handover/flag and
            // for the Langmachen (same factor for all joints of the train),
            // keyed by the train id (CRN). Deterministic mode: V4 values.
            double manualSeconds = (ProcessTimes.Sample(ProcessKey.ITP_HANDOVER_FLAG, ProcessTimes.ITP_HANDOVER_FLAG_S, EntityId)
                                    + SeparationJoints * ProcessTimes.Sample(ProcessKey.ITP_LANGMACHEN, ProcessTimes.ItpLangmachenPerJointS, EntityId))
                                   * AverageWorkerMultiplier.Value;

            // Visual inspection along both sides of the train at 0.5 m/s [7];
            // GANTRY scenario: one gantry pass instead. Not skill-scaled.
            // Stochastic: MANUAL factor (walk) or AUTOMATED factor (gantry).
            double inspectionSeconds = ProcessTimes.Sample(ProcessKey.ITP_INSPECTION,
                ProcessTimes.ItpInspectionSeconds(EntityLength), EntityId);

            double seconds = manualSeconds + inspectionSeconds;
            CalculatedDuration = TimeSpan.FromSeconds(seconds);
            return CalculatedDuration.Value;
        }

        private int GetRequiredWorkersForType(string type)
        {
            return type switch
            {
                "IncomingTrainPreparation" => 3,
                "Uncoupling" => 2,
                "Coupling" => 1,
                "Securing" => 1,
                "PushOff" => 3,
                _ => 2
            };
        }

        private bool GetRequiresLocomotiveForType(string type)
        {
            return type switch
            {
                "IncomingTrainPreparation" => true,
                _ => false
            };
        }

        private double GetBaseSecondsPerMeterForType(string type)
        {
            return type switch
            {
                "IncomingTrainPreparation" => 7,
                "Uncoupling" => 10.0,
                "Coupling" => 12.0,
                "Securing" => 8.0,
                "PushOff" => 10.0,
                _ => 10.0
            };
        }
    }
}