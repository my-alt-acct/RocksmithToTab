using System;
using System.Collections.Generic;
using System.Linq;

namespace RocksmithToTabLib
{
    public class RhythmValue
    {
        public int Duration;
        public int NoteIndex;
    }

    public class RhythmDetector
    {
        public static readonly int[] PrintableDurations = new int[]
        {
            2, 3, 4, 6, 8, 9, 12, 16, 18, 24, 32, 36, 48, 72, 96, 144, 192
        };

        private static readonly HashSet<int> PrintableSet = new HashSet<int>(PrintableDurations);

        public static List<RhythmValue> GetRhythm(List<float> noteDurations, int measureDuration, int beatDuration)
        {
            if (noteDurations == null || noteDurations.Count == 0)
            {
                return new List<RhythmValue>();
            }

            if (noteDurations.Count == 1)
            {
                var single = new List<RhythmValue>
                {
                    new RhythmValue { Duration = measureDuration, NoteIndex = 0 }
                };
                SplitDurations(single, measureDuration, beatDuration);
                return single;
            }

            float sum = noteDurations.Sum();
            if (sum <= 0f)
            {
                var fallback = new List<RhythmValue>
                {
                    new RhythmValue { Duration = measureDuration, NoteIndex = 0 }
                };
                SplitDurations(fallback, measureDuration, beatDuration);
                return fallback;
            }

            float scaling = measureDuration / sum;
            var rawEnds = new float[noteDurations.Count];
            float total = 0f;
            for (int i = 0; i < noteDurations.Count; ++i)
            {
                total += noteDurations[i] * scaling;
                rawEnds[i] = total;
            }
            rawEnds[rawEnds.Length - 1] = measureDuration;

            var snappedEnds = QuantizeByBeats(rawEnds, measureDuration, beatDuration);

            // Convert quantized boundaries into integer RhythmValues
            var ret = new List<RhythmValue>(snappedEnds.Length);
            int offset = 0;
            for (int i = 0; i < snappedEnds.Length; ++i)
            {
                int end = snappedEnds[i];
                if (end < offset)
                    end = offset;
                if (end > measureDuration)
                    end = measureDuration;

                int dur = end - offset;
                // Avoid tiny 1-tick artifacts by merging into previous or next note
                if (dur == 1 && i < snappedEnds.Length - 1)
                {
                    dur = 0;
                    end = offset;
                }

                ret.Add(new RhythmValue
                {
                    Duration = dur,
                    NoteIndex = i
                });
                offset = end;
            }

            // Ensure total equals measureDuration
            int totalAssigned = ret.Sum(r => r.Duration);
            if (totalAssigned != measureDuration && ret.Count > 0)
            {
                int diff = measureDuration - totalAssigned;
                for (int i = ret.Count - 1; i >= 0; --i)
                {
                    if (ret[i].Duration + diff >= 2 || (ret[i].Duration == 0 && diff >= 2))
                    {
                        ret[i].Duration += diff;
                        break;
                    }
                }
            }

            SplitDurations(ret, measureDuration, beatDuration);
            return ret;
        }

        /// <summary>
        /// Beat-coherent grid quantizer. Evaluates straight binary grids (8th, 16th, 32nd)
        /// against triplet grids (8thT, 16thT) per beat so humanized straight passages stay
        /// strictly straight while true triplet beats snap cleanly to triplets.
        /// </summary>
        private static int[] QuantizeByBeats(float[] rawEnds, int measureDuration, int beatDuration)
        {
            int count = rawEnds.Length;
            var snapped = new int[count];
            snapped[count - 1] = measureDuration;

            if (beatDuration <= 0)
                beatDuration = 48;

            int numBeats = Math.Max(1, (measureDuration + beatDuration - 1) / beatDuration);

            // Candidate subdivisions relative to beatDuration with complexity penalties.
            // Straight subdivisions are favored over triplets unless triplets fit significantly better.
            var candidates = BuildGridCandidates(beatDuration);

            // Group interior boundaries (indices 0 .. count-2) by their enclosing beat
            var beatIndices = new List<int>[numBeats];
            for (int b = 0; b < numBeats; ++b)
                beatIndices[b] = new List<int>();

            for (int i = 0; i < count - 1; ++i)
            {
                float pos = Math.Clamp(rawEnds[i], 0f, measureDuration);
                int b = Math.Clamp((int)(pos / beatDuration), 0, numBeats - 1);
                beatIndices[b].Add(i);
            }

            for (int b = 0; b < numBeats; ++b)
            {
                var indices = beatIndices[b];
                if (indices.Count == 0)
                    continue;

                int bStart = b * beatDuration;
                int bEnd = Math.Min(measureDuration, (b + 1) * beatDuration);

                GridCandidate bestGrid = candidates[0];
                double bestCost = double.MaxValue;

                foreach (var grid in candidates)
                {
                    double cost = grid.Penalty;
                    int prevSnapped = int.MinValue;
                    float prevRaw = float.MinValue;

                    foreach (int idx in indices)
                    {
                        float x = rawEnds[idx];
                        int s = SnapToGrid(x, bStart, bEnd, grid.Step);
                        cost += Math.Abs(x - s);

                        // Penalize collapsing two genuinely distinct notes (>= 3 ticks apart) onto the same grid point
                        if (prevSnapped != int.MinValue && s == prevSnapped && (x - prevRaw) >= 3.0f)
                        {
                            cost += 20.0;
                        }

                        // Also penalize collapsing the first note in a beat to bStart when it's not simultaneous with prev boundary
                        if (s == bStart && idx > 0 && (x - rawEnds[idx - 1]) >= 3.0f && rawEnds[idx - 1] >= bStart - 1.5f)
                        {
                            cost += 12.0;
                        }

                        // Penalize collapsing onto bEnd if the next note starts right at bEnd and raw gap is real
                        if (s == bEnd && idx < count - 1 && (rawEnds[idx + 1] - x) >= 3.0f && rawEnds[idx + 1] <= bEnd + 1.5f)
                        {
                            cost += 12.0;
                        }

                        prevSnapped = s;
                        prevRaw = x;
                    }

                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestGrid = grid;
                    }
                }

                foreach (int idx in indices)
                {
                    snapped[idx] = SnapToGrid(rawEnds[idx], bStart, bEnd, bestGrid.Step);
                }
            }

            // Enforce monotonic order
            for (int i = 1; i < count; ++i)
            {
                if (snapped[i] < snapped[i - 1])
                    snapped[i] = snapped[i - 1];
            }
            snapped[count - 1] = measureDuration;

            return snapped;
        }

        private readonly struct GridCandidate
        {
            public readonly int Step;
            public readonly double Penalty;

            public GridCandidate(int step, double penalty)
            {
                Step = step;
                Penalty = penalty;
            }
        }

        private static List<GridCandidate> BuildGridCandidates(int beatDuration)
        {
            var list = new List<GridCandidate>();

            // Quarter-note beat = 48 ticks; eighth-note beat = 24 ticks.
            void AddIfValid(int step, double penalty)
            {
                if (step >= 2 && beatDuration % step == 0 && !list.Any(g => g.Step == step))
                    list.Add(new GridCandidate(step, penalty));
            }

            AddIfValid(beatDuration, 0.0);         // Beat boundary only (quarter / eighth)
            AddIfValid(beatDuration / 2, 0.5);     // Straight 8ths (24) or 16ths (12)
            AddIfValid(beatDuration / 4, 1.8);     // Straight 16ths (12) or 32nds (6)
            AddIfValid(beatDuration / 3, 3.6);     // Triplet 8ths (16) or 16thT (8)
            AddIfValid(beatDuration / 8, 5.2);     // Straight 32nds (6) or 64ths (3)
            AddIfValid(beatDuration / 6, 6.8);     // Triplet 16ths (8) or 32ndT (4)
            AddIfValid(3, 9.5);                    // 64th notes
            AddIfValid(2, 11.5);                   // 64th triplets

            return list;
        }

        private static int SnapToGrid(float pos, int bStart, int bEnd, int step)
        {
            float rel = pos - bStart;
            int k = (int)Math.Round(rel / step);
            int snapped = bStart + k * step;
            if (snapped < bStart) snapped = bStart;
            if (snapped > bEnd) snapped = bEnd;
            return snapped;
        }

        static void SplitDurations(List<RhythmValue> durations, int measureDuration, int beatLength)
        {
            int curPos = 0;
            for (int i = 0; i < durations.Count; ++i)
            {
                if (durations[i].Duration <= 1)
                {
                    if (durations[i].Duration == 1)
                    {
                        // Absorb stray 1-tick remainder into neighbor if possible
                        if (i > 0 && PrintableSet.Contains(durations[i - 1].Duration + 1))
                        {
                            durations[i - 1].Duration += 1;
                            durations[i].Duration = 0;
                        }
                        else if (i + 1 < durations.Count)
                        {
                            durations[i + 1].Duration += 1;
                            durations[i].Duration = 0;
                        }
                    }
                    continue;
                }

                if (PrintableSet.Contains(durations[i].Duration))
                {
                    curPos += durations[i].Duration;
                    continue;
                }

                bool done = false;
                int noteEnd = curPos + durations[i].Duration;

                // First preference: split cleanly on an interior beat boundary if both halves are valid or splittable
                if (beatLength > 0)
                {
                    int firstBeatAfter = ((curPos / beatLength) + 1) * beatLength;
                    for (int splitAt = firstBeatAfter; splitAt < noteEnd; splitAt += beatLength)
                    {
                        int firstPart = splitAt - curPos;
                        int remainder = noteEnd - splitAt;
                        if (PrintableSet.Contains(firstPart) && remainder >= 2)
                        {
                            durations[i].Duration = firstPart;
                            durations.Insert(i + 1, new RhythmValue
                            {
                                Duration = remainder,
                                NoteIndex = durations[i].NoteIndex
                            });
                            done = true;
                            break;
                        }
                    }
                }

                // Second preference: largest printable duration that leaves a valid remainder
                if (!done)
                {
                    for (int p = PrintableDurations.Length - 1; p >= 0; --p)
                    {
                        int candidate = PrintableDurations[p];
                        if (candidate >= durations[i].Duration)
                            continue;
                        int remaining = durations[i].Duration - candidate;
                        if (remaining >= 2)
                        {
                            durations[i].Duration = candidate;
                            durations.Insert(i + 1, new RhythmValue
                            {
                                Duration = remaining,
                                NoteIndex = durations[i].NoteIndex
                            });
                            done = true;
                            break;
                        }
                    }
                }

                if (!done || !PrintableSet.Contains(durations[i].Duration))
                {
                    int half = durations[i].Duration / 2;
                    int other = durations[i].Duration - half;
                    durations[i].Duration = half;
                    durations.Insert(i + 1, new RhythmValue
                    {
                        Duration = other,
                        NoteIndex = durations[i].NoteIndex
                    });
                    --i;
                }
                else
                {
                    curPos += durations[i].Duration;
                }
            }
        }
    }
}
