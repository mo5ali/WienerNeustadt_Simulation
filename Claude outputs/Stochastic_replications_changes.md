# Stochastic, replicated runs: changes (1 Dec 2026)

Implements the handoff from the end-of-November results meeting. The model now runs as seeded, replicated stochastic runs with common random numbers (CRN) across scenarios. The deterministic V4 run still works as before and is the reference.

## How to run

```
dotnet run -c Release                                   # deterministic reference run (unchanged): OutputFiles/SimulationLog.json + analytics.py
dotnet run -c Release -- --scenario=EVERY --replications=20 --gzip      # pilot: 6 scenarios × 20 reps, ~1 min
python Output/replication_stats.py                      # CIs, paired comparisons, required n, results_table.html
dotnet run -c Release -- --scenario=GANTRY --rep=7 --verbose            # reproduce one run exactly, with full trace
dotnet run -c Release -- --scenario=EVERY --replications=30 --first-rep=21 --gzip   # extend the batch to 50 reps
dotnet run -c Release -- --rng-selftest                 # check generator + distributions, no simulation
```

Options: `--seed=S` (default 20261201), `--variability=s` (scales every spread; 0 = no spread, 2 = double), `--scenario=` takes one name, a comma list, or `EVERY`. Output: `bin/<cfg>/net8.0/OutputFiles/<SCENARIO>/rep_<k>.json` (or `.json.gz` with `--gzip`, about 10 times smaller: 120 uncompressed runs take about 1 GB). Every file stores scenario, seed, replication and the distributions in `metadata.run`.

## Changes per file

**Control/ResourceControlUnit.cs** (bug 1, loco pool leak). `ReturnLoco` now sends train locos (`TL…`) back to `_availableTrainLocoIds` instead of the shunting pool. New helper `IsTrainLoco`. Effect on deterministic BASE: OBTP wait drops from 26.3 h to 8 min, and 496 outbound trains depart instead of 371.

**Models/PushOffActivity.cs** (bug 2, skipped wagon groups). A cut that finds no classification track at push time is no longer dropped. It stays on the arrival track (`ResidualWagonGroupIds`, WG event `WaitingForClassificationTrack`). New constructor flag `needsOwnLoco` (residual push-off: requests a shunting loco and starts only once it has arrived). The route-switching penalty now counts drives actually made. Stochastic drive / lever / switching times, keyed by the cut's first WG.

**Control/ArrivalControlUnit.cs** (bug 2):
- All WGs go into the push-off, including those without a sort-time track (resolved again at push time).
- Cuts left behind are kept as residuals, and the train keeps its arrival track.
- When a classification track frees up, `OnClassificationTrackFreed` → `TryStartResidualPushOffs` reserves the track for the waiting destination (FIFO) and submits a residual push-off.
- If no cut of a train can get a track at all, no empty push-off is started: the whole train waits and the ITP loco goes back to the pool.

Result: every one of the 1,189 WGs reaches classification in every scenario and replication (before: BASE 143 dropped).

**Control/ClassificationControlUnit.cs**: new event `ClassificationTrackFreed` (fired after departure), comment on the loco fix, and `RandomKeyFor(train)`. OBTP and departure draws are keyed by the OBT's first WG, because the OBT id contains its creation time and differs between scenarios.

**Models/RandomStreams.cs** (new). Seeding infrastructure. Every random number is `u = U01(SplitMix64(FNV-1a-64(seed | rep | stream | entity | process | occurrence)))`:
- Uses a counter-based (keyed) generator, so there is no sequential stream that event order could shift. That is what keeps CRN synchronised when scenarios add, remove or reorder events.
- Does not use `string.GetHashCode` or `new Random()`.
- Has a separate `TrainSchedule` stream reserved for the deferred stochastic schedule, so adding it later cannot change any process-time draw.
- `--rng-selftest` checks reproducibility, scenario independence, uniformity (KS, N = 200,000) and the mean/SD/range of every distribution.
- Test vector: seed 20261201, rep 1, entity 12341, ARRIVAL_DRIVE → u = 0.8582475965563257 (also reproduced with an independent Python implementation).

**Models/ProcessTimes.cs**:
- New `ProcessKey` enum, `Dist` (triangular / uniform / fixed, inverse-CDF sampling) and the distribution table `DistFor()`, chosen per process and scenario.
- `ScenarioOverrides` lets you change one process for one scenario.
- `Sample()` returns the V4 value unchanged in deterministic mode.
- `VariabilityScale` for sensitivity runs.

**Activities.** Each one now calls `ProcessTimes.Sample` on its existing formula; the formulas themselves are unchanged:
- ArrivalDrive, DepartureDrive: whole drive time.
- ManipulationActivity (ITP): handover/flag, Langmachen and inspection, one draw each.
- Securing and Coupling: one draw per cut.
- OutboundTrainPreparation: inspection and brake test, one draw each.

**Output/SimulationLogger.cs**: `metadata.run` block (scenario, seed, replication, distributions), compact JSON for replication runs, optional gzip.

**Program.cs**: CLI and replication loop. `RunOnce` builds every piece of state fresh per run. Deterministic mode behaves as before. Replication mode prints one line per run.

**Output/replication_stats.py** (new, standard library only; uses scipy if installed). Computes:
- per KPI and scenario: mean of the replication means, SD, 95 % CI and the required number of replications;
- paired-t CIs on scenario differences (default pairs: GANTRY–ALL and every scenario vs BASE; add more with `--compare A:B`);
- CSVs and `results_table.html` in the layout of `Simulation_results_per_scenario.pdf`, with CIs instead of ±SD.

## Checks done

- Deterministic mode reproduces the bug-fixed reference bit for bit, event by event. `--variability=0` in stochastic mode does too, so the sampling adds no arithmetic drift.
- The same (seed, rep, scenario) gives a bit-identical log, and different reps differ.
- `--rng-selftest` passes all checks.
- `analytics.py` still runs on the new `SimulationLog.json`.

## Distributions (factors on the V4 value; every default has mean = V4)

| Process | Distribution | Source |
|---|---|---|
| Arrival / departure / push-off drive | Tri(0.90, 0.95, 1.15), CV 5.4 % | Family: Law (2015) ch. 6. Range: ASSUMPTION [source needed] |
| ITP handover + flag, Langmachen, walk-around inspection; securing; OBTP inspection + brake test (manual) | Tri(0.80, 0.90, 1.30), CV 10.8 % | Family: Law (2015) ch. 6. Range: ASSUMPTION [source needed]. Brake-test plausibility: 16–26 min covers [2]'s 15.35 + 0.24/wagon |
| Gantry pass (ITP, OBTP), automatic brake test | Tri(0.90, 1.00, 1.10), CV 4.1 % | ASSUMPTION [source needed] |
| Route switching per zigzag (30 s) | Tri(0.50, 0.70, 1.80), CV 28.6 % | ASSUMPTION [source needed]. Wide because the 30 s value itself is assumed |
| Screw coupling | Uniform(30, 40 s) | Wagner et al. 2023 [1]: "30–40 s" |
| DAC coupling | Tri(2.7, 2.8, 3.5 s) | [1] Table 2: per-train DAC4 average 2.7–3.5 s per coupling; mode set so mean = 3.0 s |
| DAC4 lever per push-off drive | Uniform(5, 10 s) | V4 range (≈5 s [1] + stepping in, ASSUMPTION) |

Assumptions:
- One draw per entity and process. For example, one factor for a whole OBTP inspection rather than one per wagon, because crew-, train- and weather-level variation would otherwise average away.
- Worker and loco travel times stay deterministic.
- Residual cuts: the cuts behind a waiting cut can still be pushed. No extra time is charged for setting the waiting cut aside.

None of the project papers (Boysen 2012, Marinov et al., Michal 2017, OptiYard D4.2, Jaehn 2018) gives per-process time distributions. OptiYard D4.2's Villon example uses a fixed 180 s. That is why most ranges are marked [source needed]. Candidates to check: Marinov & Viegas (2009, SIMPAT 17) and Martland (1982, PMAKE), both cited in Boysen et al. (2012).
