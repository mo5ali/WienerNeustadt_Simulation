using System.Collections.Generic;
using System.Linq;

namespace WienerNeustadtSimulation.Models
{
    // =========================================================================
    // Process times and resource requirements per scenario. Single place for
    // every value in "Process_time_and_worker_changes_V4.xlsx".
    //
    // Scenarios implemented so far:
    //   Base  = current operation, no automation ("Base" column)
    //   DAC4  = Digital Automatic Coupling level 4, on its own ("Scenario 1")
    //   DAC5  = Digital Automatic Coupling level 5, on its own ("Scenario 2"):
    //           everything in DAC 4, plus remote uncoupling and a remote /
    //           loco-initiated parking brake
    //   GANTRY = automatic brake test + automatic inspection gantry, on its
    //           own (screw couplings stay). NOTE: an automatic brake test
    //           needs the DAC electric line in reality [5]; this scenario
    //           isolates the effect of the two technologies regardless.
    //   EVA   = Elektronische Verschubstraßenanforderung (electronic route
    //           setting), on its own [4]: no route-switching penalty during
    //           push-off and no switch shunter. Arrival / departure drives:
    //           no switching modelled yet (open point), so unchanged.
    //   ALL   = DAC5 + GANTRY + EVA combined. Each rule below applies per
    //           technology, so the combination simply switches all three on
    //           (where two touch the same value, e.g. ITP workers, the
    //           stronger reduction wins).
    //
    // Pick the scenario with ProcessTimes.Active below, or on the command line:
    //   dotnet run -- --scenario=BASE
    //   dotnet run -- --scenario=DAC4
    //   dotnet run -- --scenario=DAC5
    //   dotnet run -- --scenario=GANTRY
    //   dotnet run -- --scenario=EVA
    //   dotnet run -- --scenario=ALL        (= DAC5+GANTRY+EVA)
    //
    // Source tags [n] match the Sources sheet of that workbook:
    //   [1] Wagner, Pernull, Graf, Michelberger (2023), RailBelgrade DAC paper
    //   [2] König, Pollehn, Ruf (TU Dresden 2020), BMVI/hwh DAK study, Table 2
    //   [3] Bulteel et al. (2024), TRC-30
    //   [4] Site visit Wr. Neustadt, summary 22.12.2023
    //   [5] Himmelbauer et al., Benefits, Challenges and Opportunities of the DAC
    //   [7] Siefer et al. (2020), Rang-E final report, TU Braunschweig, Table 9
    // "ASSUMPTION" = no published value; open input for sensitivity analysis.
    // =========================================================================
    public enum Scenario { Base, DAC4, DAC5, GANTRY, EVA, ALL }

    // Stochastic process-time keys. The NAME is part of the random-number key
    // (RandomStreams), so do not rename members without a reason.
    public enum ProcessKey
    {
        ARRIVAL_DRIVE,
        ITP_HANDOVER_FLAG,
        ITP_LANGMACHEN,
        ITP_INSPECTION,          // walk-around, or gantry pass in GANTRY / ALL
        PUSHOFF_DRIVE,           // travel + length penalty of one push-off drive
        PUSHOFF_UNCOUPLING,      // DAC4 lever per drive
        PUSHOFF_ROUTE_SWITCHING, // per zigzag
        SECURING,
        COUPLING,
        OBTP_INSPECTION,         // per-wagon inspection, or gantry pass
        OBTP_BRAKE_TEST,         // manual, or automatic in GANTRY / ALL
        DEPARTURE_DRIVE,
    }

    /// <summary>
    /// A distribution of a multiplicative factor F applied to a deterministic
    /// process time. Sampling by inverse transform (monotone in u), which is
    /// what keeps common random numbers synchronised between scenarios.
    /// </summary>
    public readonly struct Dist
    {
        public string Kind { get; }
        public double Min { get; }
        public double Mode { get; }
        public double Max { get; }

        private Dist(string kind, double min, double mode, double max)
        {
            Kind = kind; Min = min; Mode = mode; Max = max;
        }

        public static Dist Fixed => new Dist("Fixed", 1.0, 1.0, 1.0);

        public static Dist Triangular(double min, double mode, double max)
        {
            if (!(min <= mode && mode <= max) || min < 0)
                throw new System.ArgumentException($"Triangular needs 0 ≤ min ≤ mode ≤ max (got {min}, {mode}, {max})");
            return new Dist("Triangular", min, mode, max);
        }

        public static Dist Uniform(double min, double max)
        {
            if (!(min <= max) || min < 0)
                throw new System.ArgumentException($"Uniform needs 0 ≤ min ≤ max (got {min}, {max})");
            return new Dist("Uniform", min, (min + max) / 2.0, max);
        }

        public double Mean => Kind switch
        {
            "Triangular" => (Min + Mode + Max) / 3.0,
            "Uniform" => (Min + Max) / 2.0,
            _ => 1.0,
        };

        public double StdDev => Kind switch
        {
            "Triangular" => System.Math.Sqrt((Min * Min + Mode * Mode + Max * Max
                                              - Min * Mode - Min * Max - Mode * Max) / 18.0),
            "Uniform" => (Max - Min) / System.Math.Sqrt(12.0),
            _ => 0.0,
        };

        /// <summary>Inverse CDF at u ∈ (0, 1).</summary>
        public double Factor(double u)
        {
            switch (Kind)
            {
                case "Triangular":
                {
                    double a = Min, c = Mode, b = Max;
                    if (b - a <= 0) return a;
                    double fc = (c - a) / (b - a);
                    return u < fc
                        ? a + System.Math.Sqrt(u * (b - a) * (c - a))
                        : b - System.Math.Sqrt((1.0 - u) * (b - a) * (b - c));
                }
                case "Uniform":
                    return Min + u * (Max - Min);
                default:
                    return 1.0;
            }
        }

        public override string ToString() => Kind switch
        {
            "Triangular" => $"Tri({Min:0.###}, {Mode:0.###}, {Max:0.###})  mean={Mean:0.###} CV={StdDev / Mean:P1}",
            "Uniform" => $"Uni({Min:0.###}, {Max:0.###})  mean={Mean:0.###} CV={StdDev / Mean:P1}",
            _ => "Fixed (deterministic)",
        };
    }

    public static class ProcessTimes
    {
        // Active scenario. Default for runs without --scenario=...
        public static Scenario Active { get; set; } = Scenario.ALL;

        public static bool IsDac4 => Active == Scenario.DAC4;
        public static bool IsDac5 => Active == Scenario.DAC5 || Active == Scenario.ALL;
        public static bool HasDac => IsDac4 || IsDac5;
        public static bool IsGantry => Active == Scenario.GANTRY || Active == Scenario.ALL;
        public static bool IsEva => Active == Scenario.EVA || Active == Scenario.ALL;

        // ── Incoming train preparation (ITP) ─────────────────────────────────
        // Handover of documents + placing the protection flag. ASSUMPTION
        // (3 min; sensitivity range up to 9 min = TU Dresden fixed share [2]).
        public const double ITP_HANDOVER_FLAG_S = 180.0;

        // Visual inspection walking speed 0.5 m/s [7] = 30 m/min, over
        // 2 × train length (both sides of the train) [4][7].
        public const double ITP_INSPECTION_SPEED_M_PER_MIN = 30.0;
        public const double ITP_INSPECTION_SIDES = 2.0;

        // GANTRY: the walk/inspection is replaced by one pass through the
        // inspection gantry = train length ÷ pass speed [5]. Pass speed is an
        // ASSUMPTION (10 km/h); no published value.
        public const double GANTRY_PASS_SPEED_M_PER_MIN = 166.67;

        public static double ItpInspectionSeconds(double trainLengthM) => IsGantry
            ? trainLengthM / GANTRY_PASS_SPEED_M_PER_MIN * 60.0
            : ITP_INSPECTION_SIDES * trainLengthM / ITP_INSPECTION_SPEED_M_PER_MIN * 60.0;

        // Langmachen per separation joint: close angle cocks, separate hoses,
        // unscrew the coupling to full length. 30 s [1][2][3].
        // DAC 4 / 5: 0 s — no screw coupling or hoses; uncoupling happens
        // during the push-off drive (lever for DAC 4, remote for DAC 5) [1][5].
        public const double ITP_LANGMACHEN_PER_JOINT_S = 30.0;
        public static double ItpLangmachenPerJointS => HasDac ? 0.0 : ITP_LANGMACHEN_PER_JOINT_S;

        // 3 workers (+ 1 shunting loco). DAC 4 / 5: 2 — no joint preparation
        // left; handover + inspection only (ASSUMPTION).
        // GANTRY: 1 — inspection automated; one worker for handover + flag
        // (ASSUMPTION; with screw couplings this worker also does the
        // Langmachen at the joints).
        public static int ItpWorkers => IsGantry ? 1 : HasDac ? 2 : 3;

        // ── Coupling (cut to standing rake) ─────────────────────────────────
        // Screw coupling hands-on: hook, screw, air hoses, angle cocks.
        // 30–40 s [1] → midpoint 35 s. Worker travel is modelled separately.
        // DAC 4 / 5: ~3 s, automatic, visual check only (31.1 s / 10.2 couplings) [1].
        public const double COUPLING_SCREW_S = 35.0;
        public const double COUPLING_DAC_S = 3.0;
        public static double CouplingS => HasDac ? COUPLING_DAC_S : COUPLING_SCREW_S;

        // 1 worker. DAC 4 / 5: 0 — couples automatically; the visual check is
        // done during the rolling-stock inspection [1].
        public static int CouplingWorkers => HasDac ? 0 : 1;

        // ── Securing ────────────────────────────────────────────────────────
        // Placing brake shoes, 120 s per cut. ASSUMPTION; brake shoes are the
        // main securing method in Wr. Neustadt [4]. DAC 4: unchanged — no
        // remote parking brake [5].
        // DAC 5: ~0 s and no worker, assuming a remote / loco-initiated
        // parking brake [5]; remote-operated locking shoes already exist in
        // Neunkirchen [4].
        public const double SECURING_S = 120.0;
        public static double SecuringS => IsDac5 ? 0.0 : SECURING_S;
        public static int SecuringWorkers => IsDac5 ? 0 : 1;

        // ── Push-off ─────────────────────────────────────────────────────────
        // Uncoupling per push-off drive: 0 s. The coupling was made long in
        // ITP; the bracket is lifted off with the decoupling rod while
        // moving [4].
        // DAC 4: a person steps in and pulls the uncoupling lever, 5–10 s
        // (~5 s [1] + stepping in, ASSUMPTION) → midpoint 7.5 s.
        // DAC 5: 0 s — uncoupled remotely during the drive [1][5].
        public const double PUSHOFF_UNCOUPLING_SCREW_S = 0.0;
        public const double PUSHOFF_UNCOUPLING_DAC4_S = 7.5;
        public static double PushOffUncouplingS => IsDac4 ? PUSHOFF_UNCOUPLING_DAC4_S : PUSHOFF_UNCOUPLING_SCREW_S;

        // Route switching per zigzag, applied to every push-off drive except
        // the first (number of drives − 1 in total). ASSUMPTION 30 s;
        // sensitivity up to 350 s (Rang-E saving per movement with automatic
        // switches [7]); plausibility 520 s switching vs 960 s movement [1].
        // EVA: 0 s — the route is set electronically [4].
        public const double PUSHOFF_ROUTE_SWITCHING_S = 30.0;
        public static double PushOffRouteSwitchingS => IsEva ? 0.0 : PUSHOFF_ROUTE_SWITCHING_S;

        // 1 uncoupler (decoupling rod) + 1 switch shunter [4]. (Was 3.)
        // DAC 4: unchanged — the uncoupler pulls the lever instead of using the rod.
        // DAC 5: 1 — no uncoupler needed; the switch shunter stays.
        // EVA: switch shunter 1 → 0 ("the introduction of EVA would help
        // here" [4]); the uncoupler stays.
        public static int PushOffWorkers => (IsDac5 ? 0 : 1) + (IsEva ? 0 : 1);   // + shunting loco handed over from ITP

        // ── Outbound train preparation (OBTP) ───────────────────────────────
        // DAC 4 / 5: unchanged — inspection and brake test stay manual [1].
        // GANTRY: inspection → gantry pass time (length ÷ pass speed), brake
        // test → automated from one location [5]. Neither is scaled by worker
        // skill. Workers 2 → 1 (ASSUMPTION: one worker starts the test and
        // acts on gantry findings).
        // Inspection ≈ 3.5 min per wagon, incl. sequence cross-check
        // (≈ 1 h for 17 wagons) [4].
        public const double OBTP_INSPECTION_PER_WAGON_S = 210.0;
        // Brake test 20 min [4] (cross-check 15.35 min + 0.24 min/wagon [2]).
        public const double OBTP_BRAKE_TEST_S = 1200.0;
        // Automated brake test duration: ASSUMPTION 5 min — no published
        // value; use a sensitivity range.
        public const double OBTP_AUTO_BRAKE_TEST_S = 300.0;
        // Fallback wagon length (m) to estimate the wagon count if a train
        // carries no wagon ids in the input.
        public const double FALLBACK_WAGON_LENGTH_M = 18.0;
        public static int ObtpWorkers => IsGantry ? 1 : 2;   // + 1 train loco

        // =====================================================================
        // ── Stochastic process times (Dec 2026) ─────────────────────────────
        // =====================================================================
        // Every value above is the DETERMINISTIC reference (V4). In stochastic
        // mode (any run started with --replications / --rep, see Program.cs)
        // each process time is multiplied by a random factor F drawn from the
        // distribution below. In deterministic mode F = 1 exactly, so the
        // reference run is unchanged.
        //
        // Conventions
        //   - Distributions are given as FACTORS relative to the V4 value, so
        //     editing a V4 value above keeps the same relative spread.
        //   - Every default is MEAN-PRESERVING: E[F] = 1, i.e. the V4 value is
        //     the MEAN of the stochastic process time (the handoff allowed mode
        //     or mean; mean was chosen so expected durations equal the
        //     deterministic table and any change in waits comes from the
        //     variability itself, not from a shifted average).
        //   - One draw per entity and process (e.g. one factor for the whole
        //     OBTP inspection of a train, not one per wagon). ASSUMPTION: the
        //     dominant variation is crew / train / weather level, which per-
        //     wagon iid draws would average away (CV would shrink by √n).
        //   - Draws use inverse transform (Dist.Factor), keyed per entity in
        //     RandomStreams → common random numbers across scenarios.
        //   - Worker / loco travel times (fixed 100 m) stay deterministic.
        //
        // Families used (Law 2015, ch. 6: with no data, use a triangular
        // (min, mode, max) from expert estimates, or a uniform (min, max) when
        // only bounds are known; Law, WSC 2016 tutorial, Sect. 5):
        //   MANUAL     Tri(0.80, 0.90, 1.30): hands-on work by shunting staff.
        //              Right-skewed (cannot be much faster, can be delayed).
        //              CV ≈ 10.8 %. Range width = ASSUMPTION [source needed].
        //   AUTOMATED  Tri(0.90, 1.00, 1.10): gantry pass, automatic brake
        //              test. Symmetric, CV ≈ 4.1 %. ASSUMPTION [source needed].
        //   DRIVE      Tri(0.90, 0.95, 1.15): train / shunting-loco movements
        //              at controlled yard speed; small right skew for braking
        //              and stops. CV ≈ 5.4 %. ASSUMPTION [source needed].
        //   SWITCHING  Tri(0.50, 0.70, 1.80): manual route setting per push-off
        //              zigzag. Wide, because the 30 s value itself is an
        //              assumption. CV ≈ 28 %. ASSUMPTION [source needed].
        // Values with a source-based range:
        //   COUPLING (screw)  Uniform(30 s, 40 s) — "30–40 s" [1]; V4 = 35 s
        //                     = midpoint = mean.
        //   COUPLING (DAC)    Tri(2.7, 2.8, 3.5 s) — per-train DAC4 average per
        //                     coupling ranges 2.7–3.5 s in [1] Table 2 (31.1 s /
        //                     10.2 couplings ≈ 3.0 s); mode set so mean = 3.0 s.
        //   PUSH-OFF lever    Uniform(5 s, 10 s) — V4 range "5–10 s" (≈5 s [1]
        //   (DAC4)            + stepping in, ASSUMPTION); mean 7.5 s = V4.
        // Plausibility check for the brake test: MANUAL gives 16–26 min around
        //   the 20 min [4]; [2] gives 15.35 + 0.24/wagon ≈ 16.6–21.4 min for
        //   5–25 wagons, inside that range.
        //
        // Per-scenario configuration: DistFor() picks the family per process
        // and scenario (e.g. ITP inspection is MANUAL in Base but AUTOMATED in
        // GANTRY / ALL). To change one process for one scenario, add an entry
        // to ScenarioOverrides, e.g.
        //   ProcessTimes.ScenarioOverrides[(Scenario.EVA, ProcessKey.PUSHOFF_DRIVE)]
        //       = Dist.Triangular(0.9, 1.0, 1.1);
        // Overrides that are not mean-preserving shift the average away from V4.
        // ---------------------------------------------------------------------

        public static readonly Dist MANUAL = Dist.Triangular(0.80, 0.90, 1.30);
        public static readonly Dist AUTOMATED = Dist.Triangular(0.90, 1.00, 1.10);
        public static readonly Dist DRIVE = Dist.Triangular(0.90, 0.95, 1.15);
        public static readonly Dist SWITCHING = Dist.Triangular(0.50, 0.70, 1.80);
        public static readonly Dist COUPLING_SCREW = Dist.Uniform(30.0 / COUPLING_SCREW_S, 40.0 / COUPLING_SCREW_S);
        public static readonly Dist COUPLING_DAC = Dist.Triangular(2.7 / COUPLING_DAC_S, 2.8 / COUPLING_DAC_S, 3.5 / COUPLING_DAC_S);
        public static readonly Dist LEVER_DAC4 = Dist.Uniform(5.0 / PUSHOFF_UNCOUPLING_DAC4_S, 10.0 / PUSHOFF_UNCOUPLING_DAC4_S);

        public static Dist DistFor(ProcessKey key)
        {
            if (ScenarioOverrides.TryGetValue((Active, key), out var o)) return o;
            return key switch
            {
                ProcessKey.ARRIVAL_DRIVE => DRIVE,
                ProcessKey.ITP_HANDOVER_FLAG => MANUAL,
                ProcessKey.ITP_LANGMACHEN => MANUAL,            // 0 s with DAC → no effect
                ProcessKey.ITP_INSPECTION => IsGantry ? AUTOMATED : MANUAL,
                ProcessKey.PUSHOFF_DRIVE => DRIVE,
                ProcessKey.PUSHOFF_UNCOUPLING => LEVER_DAC4,    // only non-zero in DAC4
                ProcessKey.PUSHOFF_ROUTE_SWITCHING => SWITCHING, // 0 s with EVA → no effect
                ProcessKey.SECURING => MANUAL,                  // 0 s with DAC5 → no effect
                ProcessKey.COUPLING => HasDac ? COUPLING_DAC : COUPLING_SCREW,
                ProcessKey.OBTP_INSPECTION => IsGantry ? AUTOMATED : MANUAL,
                ProcessKey.OBTP_BRAKE_TEST => IsGantry ? AUTOMATED : MANUAL,
                ProcessKey.DEPARTURE_DRIVE => DRIVE,
                _ => Dist.Fixed,
            };
        }

        public static readonly Dictionary<(Scenario, ProcessKey), Dist> ScenarioOverrides = new();

        // Sensitivity knob (--variability=s): F' = 1 + s·(F − 1). s = 1 → the
        // distributions above; s = 0 → deterministic values with the
        // stochastic machinery still on; s = 2 → twice the spread. Keeps the
        // mean (for mean-preserving distributions).
        public static double VariabilityScale { get; set; } = 1.0;

        /// <summary>
        /// Stochastic process time. Deterministic mode → returns
        /// `deterministicSeconds` unchanged. `entityKey` must identify the
        /// same physical entity in every scenario (train id, first wagon group
        /// of a cut, first wagon group of an outbound train) for CRN.
        /// </summary>
        public static double Sample(ProcessKey key, double deterministicSeconds, string entityKey)
        {
            if (!RandomStreams.Stochastic || deterministicSeconds <= 0.0)
                return deterministicSeconds;
            double u = RandomStreams.Uniform01(RandomStream.ProcessTimes, entityKey, key.ToString());
            double f = DistFor(key).Factor(u);
            f = 1.0 + VariabilityScale * (f - 1.0);
            return deterministicSeconds * System.Math.Max(0.0, f);
        }

        public static System.TimeSpan Sample(ProcessKey key, System.TimeSpan deterministic, string entityKey) =>
            RandomStreams.Stochastic
                ? System.TimeSpan.FromSeconds(Sample(key, deterministic.TotalSeconds, entityKey))
                : deterministic;

        // Lines for the console / log metadata: process → distribution in the
        // active scenario.
        public static IEnumerable<string> DistributionSummary() =>
            System.Enum.GetValues<ProcessKey>().Select(k => $"{k,-24} {DistFor(k)}");

        // ── Helpers ─────────────────────────────────────────────────────────
        public static void Configure(string? name)
        {
            switch ((name ?? "").Trim().ToUpperInvariant())
            {
                case "": break;   // keep the default above
                case "BASE": Active = Scenario.Base; break;
                case "DAC4": Active = Scenario.DAC4; break;
                case "DAC5": Active = Scenario.DAC5; break;
                case "GANTRY": Active = Scenario.GANTRY; break;
                case "EVA": Active = Scenario.EVA; break;
                case "ALL":
                case "DAC5+GANTRY+EVA": Active = Scenario.ALL; break;
                default: throw new System.ArgumentException($"Unknown scenario '{name}'. Use BASE, DAC4, DAC5, GANTRY, EVA or ALL.");
            }
        }

        public static string Summary =>
            $"{Active} (workers: ITP={ItpWorkers}, COP={CouplingWorkers}, SEC={SecuringWorkers}, PO={PushOffWorkers}, OBTP={ObtpWorkers})";

        public static double AverageMultiplier(IEnumerable<string> allocatedWorkerIds,
                                               Dictionary<string, double> workerMultipliers)
        {
            var mods = allocatedWorkerIds
                .Where(workerMultipliers.ContainsKey)
                .Select(id => workerMultipliers[id])
                .ToList();
            return mods.Count > 0 ? mods.Average() : 1.0;
        }
    }
}
