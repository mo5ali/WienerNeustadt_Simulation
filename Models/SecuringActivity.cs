using System;
using System.Collections.Generic;
using System.Linq;

namespace WienerNeustadtSimulation.Models
{
    public class SecuringActivity : Activity
    {
        // Securing the cut on the classification track: ONE operation
        // regardless of cut length, scaled by the worker's Securing-skill
        // multiplier. Brake shoes, 120 s (ASSUMPTION) [4]; DAC 5 with remote
        // parking brake: ~0 s, no worker [5].
        // Values in Models/ProcessTimes.cs.
        public override int RequiredWorkers => ProcessTimes.SecuringWorkers;
        public override bool RequiresLocomotive => false;
        public override double BaseSecondsPerMeter => 0;  // duration is fixed, not length-based

        // No loco involved; single worker goes back to pool as a batch (same thing).
        public override bool LocoStaysWithEntity => false;
        public override bool WorkersReleasedIndividually => false;

        public string WagonGroupId { get; set; }

        public SecuringActivity(
            string wagonGroupId,
            double wagonGroupLength,
            string location,
            string area,
            string controlUnit,
            DateTime requestedAt)
            : base("Securing", wagonGroupId, wagonGroupLength, location, area, controlUnit, requestedAt)
        {
            WagonGroupId = wagonGroupId;
        }

        // Fixed duration × average worker Securing-skill multiplier. The cut
        // length is ignored — a securing is a single operation.
        public override TimeSpan CalculateDuration(Dictionary<string, double> workerMultipliers)
        {
            var modifiers = new List<double>();
            foreach (var workerId in AllocatedWorkerIds)
                if (workerMultipliers.ContainsKey(workerId))
                    modifiers.Add(workerMultipliers[workerId]);

            AverageWorkerMultiplier = modifiers.Count > 0 ? modifiers.Average() : 1.0;
            // Stochastic mode: × MANUAL factor, keyed by the cut's first wagon
            // group (EntityId is "wg1+wg2+…") for CRN. Deterministic: unchanged.
            double seconds = ProcessTimes.Sample(ProcessKey.SECURING, ProcessTimes.SecuringS, EntityId.Split('+')[0]);
            CalculatedDuration = TimeSpan.FromSeconds(seconds * AverageWorkerMultiplier.Value);
            return CalculatedDuration.Value;
        }

        protected override string GetActivityAbbreviation(string activityType) => "SEC";
    }
}
