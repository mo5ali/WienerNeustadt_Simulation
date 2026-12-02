using System;
using System.Text;

namespace WienerNeustadtSimulation.Models
{
    // =========================================================================
    // Random number control for seeded, replicated, CRN-synchronised runs.
    //
    // Every random number in the model comes from here. There is no
    // `new Random()` anywhere in the code base, and nothing uses
    // string.GetHashCode() (randomised per process in .NET).
    //
    // HOW IT WORKS: "counter-based" (keyed) uniforms instead of a sequential
    // stream. Each sample is a pure function of its key:
    //
    //     u = U01( SplitMix64( FNV-1a-64( masterSeed | replication | stream
    //                                     | entityId | process | occurrence ) ) )
    //
    //   - FNV-1a 64-bit hashes the UTF-8 bytes of the key fields. A 0x1F unit
    //     separator goes between fields, so ("ab","c") and ("a","bc") differ.
    //   - FNV-1a mixes the last bytes of a key poorly into the high bits, so the
    //     SplitMix64 finaliser (Steele, Lea & Flood 2014) is applied on top to
    //     get full avalanche: a one-character change in any field (e.g.
    //     replication 7 → 8) flips about half of the output bits.
    //   - The top 53 bits become a double in (0, 1); 0 and 1 are never hit.
    //
    // WHY THIS GIVES COMMON RANDOM NUMBERS (CRN):
    //   Same (master seed, replication, entity, process) → the same u in every
    //   scenario, no matter how many events happen before it or in what order.
    //   Scenarios that add, remove or reorder events (e.g. DAC5 skips securing,
    //   EVA changes push-off timing) can therefore not shift the streams of
    //   other entities. Process times are drawn by inverse transform from u
    //   (ProcessTimes.Dist.Factor), which is monotone, so the same u gives a
    //   "slow" draw in both scenarios → positive correlation → paired
    //   differences have lower variance.
    //
    // REPRODUCIBILITY: any single run is fully determined by
    //   (master seed, replication index, scenario). Re-running with
    //   --seed=S --rep=K --scenario=X gives a bit-identical event log.
    //
    // STREAMS: process times use RandomStream.ProcessTimes. The deferred
    // stochastic train schedule (arrival times / train compositions) is
    // reserved as RandomStream.TrainSchedule. Because the stream name is part of
    // every key, adding schedule randomness later cannot change a single
    // process-time draw; CRN between scenarios stays intact.
    //
    // DO NOT RENAME stream or ProcessKey enum members casually: their names are
    // part of the hashed key, so a rename changes all draws for that
    // process (old runs stay reproducible only with the old names).
    // =========================================================================
    public enum RandomStream
    {
        ProcessTimes,
        TrainSchedule,   // reserved for the deferred stochastic train schedule
    }

    public static class RandomStreams
    {
        // false → deterministic mode: every process time is the V4 value
        // (reference run, identical to the pre-stochastic model).
        public static bool Stochastic { get; private set; }
        public static ulong MasterSeed { get; private set; }
        public static int Replication { get; private set; }

        public static void ConfigureDeterministic()
        {
            Stochastic = false;
            MasterSeed = 0;
            Replication = 0;
        }

        public static void Configure(ulong masterSeed, int replication)
        {
            if (replication < 0) throw new ArgumentOutOfRangeException(nameof(replication));
            Stochastic = true;
            MasterSeed = masterSeed;
            Replication = replication;
        }

        /// <summary>
        /// U(0,1) for one (stream, entity, process[, occurrence]) in the current
        /// (master seed, replication). Pure function: same key → same value.
        /// Use `occurrence` only if the same entity needs the same process
        /// sampled more than once (0 for the first).
        /// </summary>
        public static double Uniform01(RandomStream stream, string entityId, string process, int occurrence = 0)
        {
            ulong h = StableHash(
                MasterSeed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Replication.ToString(System.Globalization.CultureInfo.InvariantCulture),
                stream.ToString(),
                entityId ?? "",
                process ?? "",
                occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return ToUnitInterval(SplitMix64(h));
        }

        /// <summary>
        /// Sequential generator for one keyed sub-stream, for future use where
        /// a variable number of draws is needed (e.g. the deferred stochastic
        /// schedule: one generator per train). Still CRN-safe, because the
        /// generator's seed depends only on its key.
        /// </summary>
        public static KeyedGenerator CreateGenerator(RandomStream stream, string entityId, string purpose)
        {
            ulong seed = SplitMix64(StableHash(
                MasterSeed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Replication.ToString(System.Globalization.CultureInfo.InvariantCulture),
                stream.ToString(), entityId ?? "", purpose ?? "", "generator"));
            return new KeyedGenerator(seed);
        }

        // ── Hashing ──────────────────────────────────────────────────────────

        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        /// <summary>FNV-1a 64-bit over the UTF-8 bytes of the fields, 0x1F between fields.</summary>
        public static ulong StableHash(params string[] fields)
        {
            ulong h = FnvOffsetBasis;
            for (int f = 0; f < fields.Length; f++)
            {
                if (f > 0)
                {
                    h ^= 0x1F;
                    h *= FnvPrime;
                }
                foreach (byte b in Encoding.UTF8.GetBytes(fields[f] ?? ""))
                {
                    h ^= b;
                    h *= FnvPrime;
                }
            }
            return h;
        }

        /// <summary>SplitMix64 output function (finaliser).</summary>
        public static ulong SplitMix64(ulong z)
        {
            unchecked
            {
                z += 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        /// <summary>Top 53 bits → double strictly inside (0, 1).</summary>
        public static double ToUnitInterval(ulong x) => ((x >> 11) + 0.5) * (1.0 / 9007199254740992.0);

        // ── Self-test (dotnet run -- --rng-selftest) ─────────────────────────
        // Checks, without running the yard model:
        //   1. reproducibility: same key → same u;
        //   2. CRN: the u for a key does not depend on the active scenario;
        //   3. uniformity of u (Kolmogorov–Smirnov over 200 000 keys);
        //   4. every distribution family: empirical mean / SD / min / max of the
        //      sampled factor vs. theory;
        // and prints a test vector to document the generator.
        public static int SelfTest()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            bool ok = true;
            Configure(20261201UL, 1);

            double u1 = Uniform01(RandomStream.ProcessTimes, "12341", "ARRIVAL_DRIVE");
            double u2 = Uniform01(RandomStream.ProcessTimes, "12341", "ARRIVAL_DRIVE");
            Console.WriteLine($"Test vector: seed 20261201, rep 1, ProcessTimes, entity '12341', ARRIVAL_DRIVE → u = {u1.ToString("R", inv)}");
            Console.WriteLine($"  hash(\"a\",\"bc\") = {StableHash("a", "bc"):X16}, hash(\"ab\",\"c\") = {StableHash("ab", "c"):X16}");
            Console.WriteLine($"[{(u1 == u2 ? "OK" : "FAIL")}] reproducible: same key → same u");
            ok &= u1 == u2;

            var keep = ProcessTimes.Active;
            ProcessTimes.Active = Scenario.Base;
            double uBase = Uniform01(RandomStream.ProcessTimes, "1204203", "SECURING");
            ProcessTimes.Active = Scenario.ALL;
            double uAll = Uniform01(RandomStream.ProcessTimes, "1204203", "SECURING");
            ProcessTimes.Active = keep;
            Console.WriteLine($"[{(uBase == uAll ? "OK" : "FAIL")}] CRN: u independent of the scenario (BASE {uBase:F6} = ALL {uAll:F6})");
            ok &= uBase == uAll;

            Configure(20261201UL, 2);
            double u3 = Uniform01(RandomStream.ProcessTimes, "12341", "ARRIVAL_DRIVE");
            Console.WriteLine($"[{(u3 != u1 ? "OK" : "FAIL")}] replication 2 gives a different u ({u3:F6})");
            ok &= u3 != u1;

            // Uniformity: KS statistic over N keys (critical value at 1 %: 1.63/√N).
            const int N = 200_000;
            var us = new double[N];
            for (int i = 0; i < N; i++)
                us[i] = Uniform01(RandomStream.ProcessTimes, i.ToString(inv), "SELFTEST");
            Array.Sort(us);
            double d = 0;
            for (int i = 0; i < N; i++)
                d = Math.Max(d, Math.Max((i + 1.0) / N - us[i], us[i] - (double)i / N));
            double crit = 1.63 / Math.Sqrt(N);
            Console.WriteLine($"[{(d < crit ? "OK" : "FAIL")}] uniformity: KS D = {d:F5} (1 % critical value {crit:F5}, N = {N})");
            ok &= d < crit;

            var families = new (string, Dist)[]
            {
                ("MANUAL", ProcessTimes.MANUAL), ("AUTOMATED", ProcessTimes.AUTOMATED),
                ("DRIVE", ProcessTimes.DRIVE), ("SWITCHING", ProcessTimes.SWITCHING),
                ("COUPLING_SCREW", ProcessTimes.COUPLING_SCREW), ("COUPLING_DAC", ProcessTimes.COUPLING_DAC),
                ("LEVER_DAC4", ProcessTimes.LEVER_DAC4),
            };
            foreach (var (name, dist) in families)
            {
                double sum = 0, sum2 = 0, mn = double.MaxValue, mx = double.MinValue;
                for (int i = 0; i < N; i++)
                {
                    double f = dist.Factor(Uniform01(RandomStream.ProcessTimes, i.ToString(inv), name));
                    sum += f; sum2 += f * f; mn = Math.Min(mn, f); mx = Math.Max(mx, f);
                }
                double mean = sum / N, sd = Math.Sqrt(sum2 / N - mean * mean);
                bool good = Math.Abs(mean - dist.Mean) < 4 * dist.StdDev / Math.Sqrt(N) + 1e-12
                            && Math.Abs(sd - dist.StdDev) < 0.01 * dist.StdDev + 1e-12
                            && mn >= dist.Min - 1e-12 && mx <= dist.Max + 1e-12;
                Console.WriteLine($"[{(good ? "OK" : "FAIL")}] {name,-15} mean {mean:F4} (theory {dist.Mean:F4})  SD {sd:F4} ({dist.StdDev:F4})  range [{mn:F3}, {mx:F3}] within [{dist.Min:F3}, {dist.Max:F3}]");
                ok &= good;
            }

            ConfigureDeterministic();
            Console.WriteLine(ok ? "\nRNG self-test passed." : "\nRNG self-test FAILED.");
            return ok ? 0 : 1;
        }
    }

    /// <summary>
    /// Small SplitMix64 sequential generator (Steele, Lea &amp; Flood 2014).
    /// Platform- and .NET-version-independent, unlike System.Random.
    /// </summary>
    public sealed class KeyedGenerator
    {
        private ulong _state;
        public KeyedGenerator(ulong seed) { _state = seed; }

        public double NextDouble()
        {
            // SplitMix64(s) adds the golden gamma and mixes, i.e. it is the
            // standard SplitMix64 output for state s + gamma; then advance.
            ulong x = RandomStreams.SplitMix64(_state);
            unchecked { _state += 0x9E3779B97F4A7C15UL; }
            return RandomStreams.ToUnitInterval(x);
        }
    }
}
