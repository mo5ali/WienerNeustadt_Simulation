﻿using System;
using System.Collections.Generic;
using WienerNeustadtSimulation.Engine;

namespace WienerNeustadtSimulation.Models
{
    public class OutboundTrainPreparationActivity : Activity
    {
        // OBTP duration (V4 process-time table, values in Models/ProcessTimes.cs):
        //
        //   Base:   (inspection 3.5 min × wagons + brake test 20 min) × avgWorkerMultiplier   [4]
        //   GANTRY: train length ÷ gantry pass speed + automated brake test (ASSUMPTION)    [5]
        public override int RequiredWorkers => ProcessTimes.ObtpWorkers;
        public override bool RequiresLocomotive => false;  // We'll request "Train Locomotive" separately
        public override double BaseSecondsPerMeter => 0;   // not length-based any more
        public override bool LocoStaysWithEntity => true;  // Train locomotive stays with the train
        public override bool WorkersReleasedIndividually => false;

        public bool RequiresTrainLocomotive => true;  // Custom flag for train locomotive

        public int WagonCount { get; }

        public OutboundTrainPreparationActivity(
            SimulationEngine engine,
            string trainId,
            double trainLength,
            string trackId,
            string area,
            string controlUnit,
            DateTime requestedAt,
            int wagonCount = 0,
            string? randomKey = null)
            : base(
                activityType: "OutboundTrainPreparation",
                entityId: trainId,
                entityLength: trainLength,
                location: trackId,
                area: area,
                controlUnit: controlUnit,
                requestedAt: requestedAt,
                extraDetails: $"wagons={wagonCount}")
        {
            // Fall back to an estimate from length if the input has no wagon ids.
            WagonCount = wagonCount > 0
                ? wagonCount
                : (int)Math.Max(1, Math.Round(trainLength / ProcessTimes.FALLBACK_WAGON_LENGTH_M));
            _randomKey = randomKey ?? trainId;
        }

        // Key for the random draws (CRN): the outbound train's first wagon
        // group (the OBT id contains its creation time, which differs between
        // scenarios). Falls back to the OBT id.
        private readonly string _randomKey;

        public override TimeSpan CalculateDuration(Dictionary<string, double> workerMultipliers)
        {
            AverageWorkerMultiplier = ProcessTimes.AverageMultiplier(AllocatedWorkerIds, workerMultipliers);

            // Stochastic mode: one factor for the inspection and one for the
            // brake test (MANUAL, or AUTOMATED in GANTRY / ALL). Deterministic
            // mode: the V4 values below, unchanged.
            double seconds = ProcessTimes.IsGantry
                // Automated: not scaled by worker skill.
                ? ProcessTimes.Sample(ProcessKey.OBTP_INSPECTION,
                      EntityLength / ProcessTimes.GANTRY_PASS_SPEED_M_PER_MIN * 60.0, _randomKey)
                  + ProcessTimes.Sample(ProcessKey.OBTP_BRAKE_TEST, ProcessTimes.OBTP_AUTO_BRAKE_TEST_S, _randomKey)
                : (ProcessTimes.Sample(ProcessKey.OBTP_INSPECTION,
                       WagonCount * ProcessTimes.OBTP_INSPECTION_PER_WAGON_S, _randomKey)
                   + ProcessTimes.Sample(ProcessKey.OBTP_BRAKE_TEST, ProcessTimes.OBTP_BRAKE_TEST_S, _randomKey))
                  * AverageWorkerMultiplier.Value;

            CalculatedDuration = TimeSpan.FromSeconds(seconds);
            return CalculatedDuration.Value;
        }
    }
}
