using System;
using System.Collections.Generic;
using System.Linq;

namespace WienerNeustadtSimulation.Models
{
    public class CouplingActivity : Activity
    {
        // Hands-on coupling of the incoming cut to the standing rake: ONE
        // coupling regardless of cut length, scaled by the worker's
        // Coupling-skill multiplier. Screw coupling 35 s (30–40 s [1]);
        // DAC 4: ~3 s, no worker [1].
        // Values in Models/ProcessTimes.cs.
        public override int RequiredWorkers => ProcessTimes.CouplingWorkers;
        public override bool RequiresLocomotive => false;
        public override double BaseSecondsPerMeter => 0;  // duration is fixed, not length-based

        // Set at construction time: true when coupling a locomotive to an outbound train
        // (loco stays with the train until departure); false for wagon group coupling.
        public override bool LocoStaysWithEntity { get; }

        // Workers are released individually so each is immediately dispatchable en-route
        // back to the waiting area.
        public override bool WorkersReleasedIndividually => true;

        public string WagonGroupId { get; set; }
        public string CouplingToTrainId { get; set; }

        public CouplingActivity(
            string wagonGroupId,
            double wagonGroupLength,
            string couplingToTrainId,
            string location,
            string area,
            string controlUnit,
            DateTime requestedAt,
            bool locoStaysWithEntity = false)
            : base("Coupling", wagonGroupId, wagonGroupLength, location, area, controlUnit, requestedAt)
        {
            WagonGroupId = wagonGroupId;
            CouplingToTrainId = couplingToTrainId;
            LocoStaysWithEntity = locoStaysWithEntity;
        }

        // Fixed duration × average worker Coupling-skill multiplier. The cut
        // length is ignored — coupling to the standing rake is a single
        // interface operation.
        public override TimeSpan CalculateDuration(Dictionary<string, double> workerMultipliers)
        {
            var modifiers = new List<double>();
            foreach (var workerId in AllocatedWorkerIds)
                if (workerMultipliers.ContainsKey(workerId))
                    modifiers.Add(workerMultipliers[workerId]);

            AverageWorkerMultiplier = modifiers.Count > 0 ? modifiers.Average() : 1.0;
            // Stochastic mode: screw Uniform(30, 40 s) [1] or DAC Tri(2.7, 2.8,
            // 3.5 s) [1], keyed by the cut's first wagon group (CRN).
            double seconds = ProcessTimes.Sample(ProcessKey.COUPLING, ProcessTimes.CouplingS, EntityId.Split('+')[0]);
            CalculatedDuration = TimeSpan.FromSeconds(seconds * AverageWorkerMultiplier.Value);
            return CalculatedDuration.Value;
        }

        protected override string GetActivityAbbreviation(string activityType) => "COP";
    }
}
