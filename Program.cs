using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using WienerNeustadtSimulation.Engine;
using WienerNeustadtSimulation.Control;
using WienerNeustadtSimulation.Models;
using WienerNeustadtSimulation.Infrastructure;
using System.Runtime.InteropServices;
using WienerNeustadtSimulation.Entities;
using WienerNeustadtSimulation.Output;

namespace WienerNeustadtSimulation
{
    class Program
    {
        // ─── Command line ─────────────────────────────────────────────────────
        //
        //   dotnet run -- [inboundFile.json] [options]
        //
        //   (no options)            Deterministic reference run of the default
        //                           scenario (ProcessTimes.Active), V4 process
        //                           times, output OutputFiles/SimulationLog.json,
        //                           then analytics.py — exactly as before.
        //   --scenario=X            BASE | DAC4 | DAC5 | GANTRY | EVA | ALL,
        //                           or a comma list, e.g. --scenario=BASE,ALL,
        //                           or EVERY (= all six scenarios).
        //   --replications=N        Stochastic: run replications 1..N of every
        //                           selected scenario. Output per run:
        //                           OutputFiles/<SCENARIO>/rep_<k>.json
        //   --first-rep=K           With --replications: run K..K+N-1 instead
        //                           (to add replications to an existing batch).
        //   --rep=K                 Stochastic: run only replication K
        //                           (reproduce a single run exactly).
        //   --seed=S                Master seed (default 20261201). A run is
        //                           fully determined by (seed, rep, scenario).
        //   --variability=s         Scale the spread of every distribution
        //                           (default 1; 0 = no spread). See ProcessTimes.
        //   --verbose               Keep the full event trace on the console
        //                           in replication mode (default: one line/run).
        //   --gzip                  Write rep_<k>.json.gz instead of rep_<k>.json
        //                           (~10× smaller; replication_stats.py reads both).
        //   --rng-selftest          Check the random-number generator and the
        //                           distributions (no simulation), then exit.
        //
        // Examples:
        //   dotnet run -c Release -- --scenario=EVERY --replications=20
        //   dotnet run -c Release -- --scenario=GANTRY --rep=7 --verbose
        //   dotnet run -c Release -- --scenario=EVERY --replications=10 --first-rep=21
        public const ulong DEFAULT_MASTER_SEED = 20261201UL;

        static readonly string[] AllScenarioNames = { "BASE", "DAC4", "DAC5", "GANTRY", "EVA", "ALL" };

        static int Main(string[] args)
        {
            try
            {
                Console.WriteLine("╔════════════════════════════════════════════════════════════╗");
                Console.WriteLine("║   Wiener Neustadt Train Shunting Yard Simulation           ║");
                Console.WriteLine("╚════════════════════════════════════════════════════════════╝\n");

                string? Opt(string name) => args
                    .FirstOrDefault(a => a.StartsWith($"--{name}=", StringComparison.OrdinalIgnoreCase))
                    ?.Substring(name.Length + 3);
                bool Flag(string name) => args.Any(a => string.Equals(a, $"--{name}", StringComparison.OrdinalIgnoreCase));

                var scenarioArg = Opt("scenario");
                var replicationsArg = Opt("replications");
                var repArg = Opt("rep");
                var firstRepArg = Opt("first-rep");
                var seedArg = Opt("seed");
                var variabilityArg = Opt("variability");
                bool verbose = Flag("verbose");
                bool gzip = Flag("gzip");
                var positional = args.Where(a => !a.StartsWith("--")).ToArray();

                // Generator / distribution self-test, no simulation.
                if (Flag("rng-selftest"))
                    return RandomStreams.SelfTest();

                // Inbound file (positional argument, as before).
                var inboundPath = positional.Length > 0 ? positional[0] : Path.Combine(AppContext.BaseDirectory, "InputFiles", "InboundTrains_WN_2025-01.json");
                if (!File.Exists(inboundPath))
                {
                    Console.Error.WriteLine($"   Inbound file not found: {inboundPath}");
                    Console.Error.WriteLine($"   Current working directory: {Directory.GetCurrentDirectory()}");
                    Console.Error.WriteLine($"   Application directory: {AppContext.BaseDirectory}");
                    return 2;
                }

                if (variabilityArg != null)
                    ProcessTimes.VariabilityScale = double.Parse(variabilityArg, CultureInfo.InvariantCulture);

                var outputFolder = Path.Combine(AppContext.BaseDirectory, "OutputFiles");
                bool stochastic = replicationsArg != null || repArg != null;

                // ── Deterministic reference run (unchanged behaviour) ─────────
                if (!stochastic)
                {
                    if (scenarioArg != null && (scenarioArg.Contains(',') || scenarioArg.Equals("EVERY", StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException("A scenario list / EVERY needs --replications=N (or --rep=K).");
                    ProcessTimes.Configure(scenarioArg);
                    RandomStreams.ConfigureDeterministic();
                    Console.WriteLine($"🔧 Scenario: {ProcessTimes.Summary}  [deterministic, V4 values]\n");

                    var logPath = Path.Combine(outputFolder, "SimulationLog.json");
                    Console.WriteLine($"📝 Logging to: {logPath}\n");
                    RunOnce(inboundPath, logPath, ProcessTimes.Active.ToString().ToUpperInvariant(), null, null);

                    // Run the Python analytics script (Step 1 — process durations).
                    // Wrapped in try/catch so a missing Python interpreter or a
                    // missing openpyxl install just prints a warning instead of
                    // failing the whole simulation.
                    RunPythonAnalytics();

                    Console.WriteLine("\n═══════════════════════════════════════════════════════════");
                    Console.WriteLine("                   SIMULATION COMPLETE                     ");
                    Console.WriteLine("════════════════════════════════════════════════════════════\n");
                    Console.WriteLine("✓ Simulation finished successfully");
                    return 0;
                }

                // ── Stochastic replications ───────────────────────────────────
                ulong masterSeed = seedArg != null
                    ? ulong.Parse(seedArg, CultureInfo.InvariantCulture)
                    : DEFAULT_MASTER_SEED;

                List<int> reps;
                if (repArg != null)
                {
                    reps = new List<int> { int.Parse(repArg, CultureInfo.InvariantCulture) };
                }
                else
                {
                    int n = int.Parse(replicationsArg!, CultureInfo.InvariantCulture);
                    int first = firstRepArg != null ? int.Parse(firstRepArg, CultureInfo.InvariantCulture) : 1;
                    if (n < 1 || first < 1) throw new ArgumentException("--replications and --first-rep must be ≥ 1");
                    reps = Enumerable.Range(first, n).ToList();
                }

                List<string> scenarios;
                if (scenarioArg == null)
                    scenarios = new List<string> { ScenarioDirName(ProcessTimes.Active) };
                else if (scenarioArg.Equals("EVERY", StringComparison.OrdinalIgnoreCase))
                    scenarios = AllScenarioNames.ToList();
                else
                    scenarios = scenarioArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

                Console.WriteLine($"🎲 Stochastic replications: scenarios [{string.Join(", ", scenarios)}], reps {reps.First()}..{reps.Last()}, master seed {masterSeed}, variability ×{ProcessTimes.VariabilityScale.ToString(CultureInfo.InvariantCulture)}");
                Console.WriteLine($"   Output: {outputFolder}{Path.DirectorySeparatorChar}<SCENARIO>{Path.DirectorySeparatorChar}rep_<k>.json\n");

                var realOut = Console.Out;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                foreach (var scenarioName in scenarios)
                {
                    ProcessTimes.Configure(scenarioName);
                    var dirName = ScenarioDirName(ProcessTimes.Active);
                    Console.WriteLine($"── {ProcessTimes.Summary}");
                    foreach (var line in ProcessTimes.DistributionSummary())
                        Console.WriteLine($"     {line}");

                    foreach (var rep in reps)
                    {
                        // Scenario is configured first; the random streams are
                        // keyed by (seed, rep, entity, process) only — NOT by the
                        // scenario — which is what makes them common random
                        // numbers across scenarios.
                        RandomStreams.Configure(masterSeed, rep);
                        var logPath = Path.Combine(outputFolder, dirName, gzip ? $"rep_{rep}.json.gz" : $"rep_{rep}.json");
                        // Don't leave both formats of the same replication behind.
                        var otherFormat = gzip ? logPath[..^3] : logPath + ".gz";
                        if (File.Exists(otherFormat)) File.Delete(otherFormat);

                        var runSw = System.Diagnostics.Stopwatch.StartNew();
                        if (!verbose) Console.SetOut(TextWriter.Null);
                        RunSummary summary;
                        try
                        {
                            summary = RunOnce(inboundPath, logPath, dirName, masterSeed, rep, compact: true);
                        }
                        finally
                        {
                            if (!verbose) Console.SetOut(realOut);
                        }
                        Console.WriteLine($"   {dirName,-6} rep {rep,3}: {runSw.Elapsed.TotalSeconds,5:F1} s | OBTs departed {summary.OutboundTrainsDeparted,4} | WGs still waiting on arrival tracks {summary.WaitingWagonGroups} | end {summary.EndTime:dd.MM. HH:mm} → {Path.GetRelativePath(outputFolder, logPath)}");
                    }
                }

                Console.WriteLine($"\n✓ {scenarios.Count * reps.Count} run(s) finished in {sw.Elapsed.TotalMinutes:F1} min.");
                Console.WriteLine("  Next: python Output/replication_stats.py   (aggregates all rep_<k>.json files)");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"\n Fatal Error: {ex.Message}");
                Console.Error.WriteLine(ex.StackTrace);
                return 99;
            }
        }

        static string ScenarioDirName(Scenario s) => s.ToString().ToUpperInvariant();

        public record RunSummary(int OutboundTrainsDeparted, int WaitingWagonGroups, DateTime EndTime);

        // One complete simulation run with the scenario and random streams that
        // are currently configured (ProcessTimes.Active, RandomStreams). All
        // simulation state (engine, control units, tracks, input DTOs) is built
        // fresh here, so consecutive runs in one process are independent.
        static RunSummary RunOnce(string inboundPath, string logPath, string scenarioName,
                                  ulong? masterSeed, int? replication, bool compact = false)
        {
            // Initialize logger
            SimulationLogger.Instance.Initialize(logPath);
            SimulationLogger.Instance.Compact = compact;
            SimulationLogger.Instance.SetRunInfo("scenario", scenarioName);
            SimulationLogger.Instance.SetRunInfo("stochastic", RandomStreams.Stochastic);
            SimulationLogger.Instance.SetRunInfo("masterSeed", masterSeed?.ToString(CultureInfo.InvariantCulture));
            SimulationLogger.Instance.SetRunInfo("replication", replication);
            SimulationLogger.Instance.SetRunInfo("variabilityScale", ProcessTimes.VariabilityScale);
            SimulationLogger.Instance.SetRunInfo("workers", ProcessTimes.Summary);
            SimulationLogger.Instance.SetRunInfo("distributions", RandomStreams.Stochastic
                ? ProcessTimes.DistributionSummary().ToList()
                : new List<string> { "deterministic (V4 values)" });
            SimulationLogger.Instance.SetRunInfo("inboundFile", Path.GetFileName(inboundPath));

            Console.WriteLine($"[Load incoming trains file: {inboundPath}]");
            var json = File.ReadAllText(inboundPath);
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var root = JsonSerializer.Deserialize<InboundRoot>(json, opts)
                       ?? throw new Exception("Failed to parse inbound JSON");

            Console.WriteLine($"✓ Loaded {root.InboundTrains?.Count ?? 0} inbound trains");
            Console.WriteLine($"✓ Loaded {root.WagonGroups?.Count ?? 0} wagon groups");

            // Load infrastructure data
            var infrastructurePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "InputFiles", "Infrastructure_WienerNeustadt_V20.json");
            Console.WriteLine($"📂 Loading infrastructure file: {infrastructurePath}");
            var infrastructureJson = File.ReadAllText(infrastructurePath);
            var infrastructureRoot = JsonSerializer.Deserialize<InfrastructureRoot>(infrastructureJson, opts)
                       ?? throw new Exception("Failed to parse infrastructure JSON");

            Console.WriteLine($"✓ Loaded {infrastructureRoot.TrackSegments?.Count ?? 0} track segments\n");


            // Load resource pool
            var resourcePoolPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "InputFiles", "ResourcePool.json");
            Console.WriteLine($"📂 Loading resource pool file: {resourcePoolPath}");
            var resourcePoolJson = File.ReadAllText(resourcePoolPath);
            var resourcePool = JsonSerializer.Deserialize<ResourcePoolRoot>(resourcePoolJson, opts)
                       ?? throw new Exception("Failed to parse resource pool JSON");

            Console.WriteLine($"✓ Loaded {resourcePool.Workers?.Count ?? 0} workers");
            Console.WriteLine($"✓ Loaded {resourcePool.ShuntingLocomotives?.Count ?? 0} shunting locomotives\n");
            // NEW: write static resource metadata into the CSV (for the visualizer)
            SimulationLogger.Instance.WriteResourceMetadata(
                resourcePool,
                trainLocoCount: 100,
                exitGateCount: 1,
                shuntingLocoSpeedMetersPerMinute: 25.0
            );

            // Create simulation engine
            var engine = new SimulationEngine();

            // Initialize infrastructure
            Console.WriteLine("[Initializing infrastructure...]");
            var arrivalTracks = CreateArrivalTracks(infrastructureRoot);
            var classificationTracks = CreateClassificationTracks(infrastructureRoot);
            Console.WriteLine($"✓ Created {arrivalTracks.Count} arrival tracks");
            Console.WriteLine($"✓ Created {classificationTracks.Count} classification tracks\n");

            // Parse wagon group data from input
            var wagonGroupData = ParseWagonGroupData(root);

            // Parse wagon data
            var wagonData = ParseWagonData(root);

            // Calculate wagon group lengths from their wagons
            foreach (var wg in wagonGroupData.Values)
            {
                if (wg.WagonIds != null && wg.WagonIds.Count > 0)
                {
                    double calculatedLength = 0;
                    foreach (var wagonId in wg.WagonIds)
                    {
                        if (wagonData.ContainsKey(wagonId))
                        {
                            calculatedLength += wagonData[wagonId].Length ?? 0;
                        }
                    }
                    wg.Length = calculatedLength;
                    Console.WriteLine($"  → WagonGroup {wg.ID}: {wg.WagonIds.Count} wagons = {calculatedLength}m");
                }
            }

            SimulationLogger.Instance.WriteInboundMetadata(root);

            // Create control units (in correct dependency order!)
            Console.WriteLine("\n[Initializing control units...]");

            // 1. ResourceControlUnit (no dependencies)
            var resourceControl = new ResourceControlUnit(engine, resourcePool);
            Console.WriteLine("✓ ResourceControlUnit initialized");

            // 2. ClassificationControlUnit (depends on ResourceCU)
            var classificationControl = new ClassificationControlUnit(
                engine,
                resourceControl,
                classificationTracks,
                wagonGroupData
            );
            Console.WriteLine("✓ ClassificationControlUnit initialized");

            // 3. ArrivalControlUnit (depends on both ResourceCU and ClassificationCU)
            var arrivalControl = new ArrivalControlUnit(
                engine,
                classificationControl,
                resourceControl,
                arrivalTracks,
                classificationTracks,
                wagonGroupData
            );
            Console.WriteLine("✓ ArrivalControlUnit initialized");

            // Wire the back-edge: when an OBT is created on a classification
            // track, the destination is no longer eligible to be sorted to
            // that same track, so ArrivalCU drops the mapping. New WGs of
            // that destination get a fresh track assignment on the next
            // RunSortingMethod call.
            classificationControl.DestinationCommittedToOutbound += (destination, _) =>
                arrivalControl.ReleaseDestinationMapping(destination);
            Console.WriteLine("✓ Wired DestinationCommittedToOutbound → ReleaseDestinationMapping\n");

            // A departed outbound train frees its classification track →
            // ArrivalCU starts residual push-offs for WGs that were waiting
            // on an arrival track (bug fix for the old "skipped WG" issue).
            classificationControl.ClassificationTrackFreed += arrivalControl.OnClassificationTrackFreed;

            // Departure counter for the one-line run summary (one event per departure).
            int outboundDeparted = 0;
            classificationControl.ClassificationTrackFreed += _ => outboundDeparted++;



            // Schedule inbound train arrivals
            Console.WriteLine("[Scheduling train arrivals...]");
            int scheduledCount = 0;
            foreach (var t in root.InboundTrains ?? new List<TrainDto>())
            {
                if (string.IsNullOrWhiteSpace(t.Time))
                {
                    Console.WriteLine($"[Skipping train {t.ID} - no Time provided]");
                    continue;
                }

                if (!DateTime.TryParse(t.Time, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var simTime))
                {
                    Console.WriteLine($"[Skipping train {t.ID} - invalid Time format: {t.Time}]");
                    continue;
                }

                engine.Schedule(
                    simTime.ToUniversalTime(),
                    () => arrivalControl.HandleTrainArrival(t, simTime.ToUniversalTime()),
                    $"TrainArrives-{t.ID}"
                );
                scheduledCount++;
            }
            Console.WriteLine($"✓ Scheduled {scheduledCount} train arrival events\n");
            // we will not consider wagons for now, so dont even mention them, so no "0 wagons"
            //instead of this 
            //01.01.2025 - 09:26:20 | ResourceCU: Charles traveling to track 703(100m 75s) for 'Act_PO_250101092620_ArrivalCU_12341'
            //01.01.2025 - 09:26:20 | ResourceCU: Lewis traveling to track 703(100m 75s) for 'Act_PO_250101092620_ArrivalCU_12341'
            //01.01.2025 - 09:26:20 | ResourceCU: Max traveling to track 703(100m 75s) for 'Act_PO_250101092620_ArrivalCU_12341'
            //make this
            //01.01.2025 - 09:26:20 | ResourceCU: Charles(75s100m) Lewis(75s100m) Max(75s100m) traveling to track 703 for 'Act_PO_250101092620_ArrivalCU_12341'
            // remove these (dont mention the check at all unless it is positive (train completed))
            //01.01.2025 - 09:37:06 | ClassifCU: checking completion for track 615
            //01.01.2025 - 09:37:06 | ClassifCU: track 615 has 1 WGs, total length = 32, 0m, 0 wagons
            //01.01.2025 - 09:37:06 | ClassifCU: train not yet complete(32, 0m < 100m)
            //make those one line
            //01.01.2025 - 09:43:52 | ClassifCU: DONE 'Act_SEC_250101093535_ClassificationCU_1234102'
            //01.01.2025 - 09:43:52 | ClassifCU: 1234102 is now SECURED
            //so they become
            //01.01.2025 - 09:43:52 | ClassifCU: DONE 'Act_SEC_250101093535_ClassificationCU_1234102' 1234102 is SECURED
            //when an activity in done dont do this
            //01.01.2025-09:38:00 | ArrivalCU: DONE 'Act_ITP_250101090600_ArrivalCU_12342' for train 12342
            //01.01.2025 - 09:38:00 | ResourceCU: Fernando returned to pool
            //01.01.2025 - 09:38:00 | ResourceCU: George returned to pool
            //01.01.2025 - 09:38:00 | ResourceCU: Lando returned to pool
            // if none of the workers are immediatly aclocated to another task say..
            //01.01.2025-09:38:00 | ArrivalCU: DONE 'Act_ITP_250101090600_ArrivalCU_12342' for train 12342
            //01.01.2025 - 09:38:00 | ResourceCU: Fernando, George, Lando become available, returning to waiting area
            // Run simulation
            Console.WriteLine("═══════════════════════════════════════════════════════════");
            Console.WriteLine("                    SIMULATION START                       ");
            Console.WriteLine("═══════════════════════════════════════════════════════════\n");

            engine.Run();

            // Close logger
            SimulationLogger.Instance.Close();

            int departed = outboundDeparted;
            return new RunSummary(departed, arrivalControl.WaitingResidualWagonGroups, engine.Now);
        }

        // Spawns Output/analytics.py to refresh SimulationAnalytics.xlsx.
        // analytics.py resolves its own input/output paths off __file__, so we
        // just locate the script and invoke it. We try `python` first then
        // `python3` (Linux/macOS default name) so this works on both platforms
        // without configuration. Errors are printed but do not fail the run —
        // the C# sim itself has already produced SimulationLog.json at this
        // point, so the user can always re-run analytics manually.
        static void RunPythonAnalytics()
        {
            try
            {
                // bin/Debug/net8.0/  →  ../../../Output/analytics.py
                var scriptPath = Path.GetFullPath(
                    Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Output", "analytics.py"));

                if (!File.Exists(scriptPath))
                {
                    Console.WriteLine($"⚠ analytics.py not found at {scriptPath} — skipping.");
                    return;
                }

                Console.WriteLine($"\n📊 Running analytics: {scriptPath}");

                foreach (var interpreter in new[] { "python", "python3", "py" })
                {
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = interpreter,
                            Arguments = $"\"{scriptPath}\"",
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        };
                        using var proc = System.Diagnostics.Process.Start(psi);
                        if (proc == null) continue;

                        proc.WaitForExit(60_000);
                        var stdout = proc.StandardOutput.ReadToEnd();
                        var stderr = proc.StandardError.ReadToEnd();
                        if (!string.IsNullOrWhiteSpace(stdout)) Console.Write(stdout);
                        if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.Write(stderr);

                        if (proc.ExitCode != 0)
                            Console.Error.WriteLine($"⚠ analytics.py exited with code {proc.ExitCode} (interpreter '{interpreter}')");
                        return;  // success or non-zero exit; either way, don't try the next interpreter
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // Interpreter not found on PATH; try the next one.
                        continue;
                    }
                }

                Console.Error.WriteLine("⚠ Could not find a Python interpreter on PATH (tried: python, python3, py).");
                Console.Error.WriteLine("   Install Python 3 and `pip install openpyxl`, then re-run, or invoke analytics.py manually.");
            }
            catch (Exception aex)
            {
                Console.Error.WriteLine($"⚠ Could not run analytics.py: {aex.Message}");
            }
        }

        static List<Track> CreateArrivalTracks(InfrastructureRoot infrastructureRoot)
        {
            var tracks = new List<Track>();
            var arrivalSegments = infrastructureRoot.TrackSegments?
                .Where(ts => ts.RailwayStationArea == "ArrivalArea")
                .ToList() ?? new List<TrackSegmentDto>();

            foreach (var segment in arrivalSegments)
            {
                var track = new Track(segment.TrackId.ToString("D4"), segment.Length)
                {
                    RealLifeID = segment.GetMapIdAsString(),
                    // Use the canonical short form ("Arrival") rather than the
                    // RailwayStationArea suffix ("ArrivalArea") from the JSON.
                    // Activities, workers, and the area filter all compare on
                    // this short form, so anything that takes its area from a
                    // Track (ITP, PushOff, ArrivalDrive) lines up correctly.
                    Area = "Arrival",
                    Designation = "Arrival",
                    SegmentIds = new List<string> { segment.Id.ToString() }
                };
                tracks.Add(track);
            }

            return tracks;
        }

        static List<Track> CreateClassificationTracks(InfrastructureRoot infrastructureRoot)
        {
            var tracks = new List<Track>();
            var classificationSegments = infrastructureRoot.TrackSegments?
                .Where(ts => ts.RailwayStationArea == "ClassificationArea")
                .ToList() ?? new List<TrackSegmentDto>();

            foreach (var segment in classificationSegments)
            {
                var track = new Track(segment.TrackId.ToString("D4"), segment.Length)
                {
                    RealLifeID = segment.GetMapIdAsString(),
                    // Canonical short form — see CreateArrivalTracks for the why.
                    Area = "Classification",
                    Designation = "Classification",
                    SegmentIds = new List<string> { segment.Id.ToString() }
                };
                tracks.Add(track);
            }

            return tracks;
        }

        static Dictionary<string, WagonGroupDto> ParseWagonGroupData(InboundRoot root)
        {
            var dict = new Dictionary<string, WagonGroupDto>();

            if (root.WagonGroups != null)
            {
                foreach (var wg in root.WagonGroups)
                {
                    if (wg.ID != null)
                        dict[wg.ID] = wg;
                }
            }

            return dict;
        }

        static Dictionary<string, WagonDto> ParseWagonData(InboundRoot root)
        {
            var dict = new Dictionary<string, WagonDto>();

            if (root.Wagons != null)
            {
                foreach (var wagon in root.Wagons)
                {
                    if (wagon.ID != null)
                        dict[wagon.ID] = wagon;
                }
            }

            return dict;
        }
    }
}