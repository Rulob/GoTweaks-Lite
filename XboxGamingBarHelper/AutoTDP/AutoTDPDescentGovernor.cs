using System;

namespace XboxGamingBarHelper.AutoTDP
{
    /// <summary>
    /// Decides when AutoTDP may lower the wattage, and remembers which wattages were too low.
    ///
    /// Going up is cheap (a little extra power), going down too far is a visible stutter, so the
    /// two are not symmetric: AutoTDP climbs at once and only comes down slowly, after the frame
    /// rate has held, one step at a time, waiting to see the effect of each step. When a step down
    /// makes the FPS dip, the wattage before it becomes a floor for a while (longer each time it
    /// fails again), so AutoTDP stops testing the same limit over and over.
    ///
    /// Plain logic with the time passed in: no hardware or settings access.
    /// </summary>
    internal sealed class AutoTDPDescentGovernor
    {
        // How long the FPS has to hold at the target before a step down.
        private const double SteadySeconds = 4;
        // Time between two steps down at the target, so each one's effect is visible first: the
        // chip keeps running on its short-term (SPPT / FPPT) allowance for a moment.
        private const double StepSeconds = 4;
        // ... and the longest it waits while the chip still draws more than the new limit.
        private const double StepSecondsWhileAboveLimit = 8;
        // No step down this soon after a step up.
        private const double HoldAfterIncreaseSeconds = 8;
        // FPS clearly above the target (no FPS limit set): there is headroom for sure.
        private const double AboveSeconds = 2;
        private const double AboveStepSeconds = 2;
        private const int AboveMaxStep = 3;
        // The limit is well above what the chip draws: lowering it towards the draw costs nothing.
        private const double SlackWatts = 3;
        private const int SlackKeepWatts = 2;
        private const int SlackMaxStep = 4;
        private const double SlackStepSeconds = 2;
        // GPU this busy at the target: no headroom, so don't try for a while.
        private const double BusyGpuPercent = 97;
        private const double BusyGpuWaitSeconds = 30;
        // A hitch restarts the steady time, but not forever: some games always hitch.
        private const double MaxHitchWaitSeconds = 20;
        // A dip this soon after a step down is blamed on it.
        private const double BlameSeconds = 12;
        private const double DipSeconds = 0.5;
        private const double FirstFloorSeconds = 45;
        private const double MaxFloorSeconds = 360;

        private DateTime lastChange = DateTime.MinValue;
        private DateTime lastIncrease = DateTime.MinValue;
        private DateTime lastDecrease = DateTime.MinValue;
        private DateTime steadySince = DateTime.MinValue;
        private DateTime aboveSince = DateTime.MinValue;
        private DateTime belowSince = DateTime.MinValue;
        private int beforeDecrease;

        private int floor;
        private DateTime floorUntil = DateTime.MinValue;
        private double floorSeconds;

        // Package power over the last seconds (the sensor updates about once a second).
        private readonly double[] draw = new double[16];
        private int drawIndex;
        private int drawCount;

        /// <summary>The wattage AutoTDP currently won't go below, or 0.</summary>
        public int Floor(DateTime now) => now < floorUntil ? floor : 0;

        /// <summary>True just after a step down, while its effect on the FPS is being watched.</summary>
        public bool IsWatching(DateTime now) =>
            lastDecrease > lastIncrease && (now - lastDecrease).TotalSeconds < StepSeconds;

        /// <summary>
        /// True when the FPS has been under the target for a moment right after a step down: undo it.
        /// </summary>
        public bool ShouldUndo(DateTime now) =>
            Blamed(now) && belowSince != DateTime.MinValue && (now - belowSince).TotalSeconds >= DipSeconds;

        /// <summary>Forgets everything (new game, new target or limits, AutoTDP off).</summary>
        public void Reset()
        {
            lastChange = lastIncrease = lastDecrease = DateTime.MinValue;
            steadySince = aboveSince = belowSince = floorUntil = DateTime.MinValue;
            beforeDecrease = floor = 0;
            floorSeconds = 0;
            drawIndex = drawCount = 0;
        }

        /// <summary>Feeds one FPS sample (about 4 a second).</summary>
        /// <param name="packageWatts">Whole-chip draw, or 0 / negative when unknown.</param>
        public void Observe(DateTime now, double fps, double target, bool hitch, double packageWatts)
        {
            if (lastChange == DateTime.MinValue) lastChange = now;

            if (packageWatts > 0)
            {
                draw[drawIndex] = packageWatts;
                drawIndex = (drawIndex + 1) % draw.Length;
                if (drawCount < draw.Length) drawCount++;
            }

            double tolerance = Math.Max(1.0, target * 0.02);
            if (fps < target - tolerance)
            {
                steadySince = DateTime.MinValue;
                if (belowSince == DateTime.MinValue) belowSince = now;
            }
            else
            {
                belowSince = DateTime.MinValue;
                if (steadySince == DateTime.MinValue) steadySince = now;
                else if (hitch && (now - lastChange).TotalSeconds < MaxHitchWaitSeconds) steadySince = now;
            }

            if (fps > target + Math.Max(6.0, target * 0.12))
            {
                if (aboveSince == DateTime.MinValue) aboveSince = now;
            }
            else
            {
                aboveSince = DateTime.MinValue;
            }
        }

        /// <summary>The wattage to use now: <paramref name="current"/>, or less when it is safe.</summary>
        public int Next(DateTime now, int current, int min, double fps, double target, double gpuPercent)
        {
            if (current <= min) return current;

            double sinceChange = (now - lastChange).TotalSeconds;
            bool clearlyAbove = aboveSince != DateTime.MinValue && (now - aboveSince).TotalSeconds >= AboveSeconds;
            double peakDraw = PeakDraw();
            int next = current;

            if (clearlyAbove)
            {
                if (sinceChange < AboveStepSeconds) return current;
                // FPS falls less than power does, so a linear estimate stays on the safe side.
                // Cap at current - 1 so low wattages (e.g. 8W at 68/60 FPS -> Ceiling(7.06)=8)
                // still step down instead of stalling indefinitely.
                int estimate = (int)Math.Ceiling(current * target / fps);
                next = Math.Min(current - 1, Math.Max(estimate, current - AboveMaxStep));
            }
            else
            {
                if (steadySince == DateTime.MinValue || (now - steadySince).TotalSeconds < SteadySeconds) return current;
                if (lastIncrease != DateTime.MinValue && (now - lastIncrease).TotalSeconds < HoldAfterIncreaseSeconds) return current;

                if (peakDraw > 0 && peakDraw <= current - SlackWatts)
                {
                    if (sinceChange < SlackStepSeconds) return current;
                    next = Math.Max((int)Math.Ceiling(peakDraw) + SlackKeepWatts, current - SlackMaxStep);
                }
                else
                {
                    double wait = peakDraw > current + 1 ? StepSecondsWhileAboveLimit : StepSeconds;
                    if (gpuPercent >= BusyGpuPercent) wait = BusyGpuWaitSeconds;
                    if (sinceChange < wait) return current;
                    next = current - 1;
                }
            }

            next = Math.Max(next, Math.Max(min, Floor(now)));
            return Math.Min(next, current);
        }

        /// <summary>Call when a lower wattage is applied.</summary>
        public void OnDecrease(DateTime now, int from)
        {
            beforeDecrease = from;
            lastDecrease = lastChange = now;
        }

        /// <summary>
        /// Call when AutoTDP wants to go up from <paramref name="from"/> to <paramref name="to"/>.
        /// Right after a step down it goes back to at least the wattage that worked, and keeps
        /// that as the floor. Returns the wattage to apply.
        /// </summary>
        public int OnIncrease(DateTime now, int from, int to)
        {
            if (Blamed(now))
            {
                to = Math.Max(to, beforeDecrease);
                // Failing again at the same (or lower) wattage soon after the last floor ran out:
                // hold it for longer this time. Don't double for a first-time dip at a different
                // higher wattage while an older lower floor hasn't expired yet.
                double sinceFloorExpired = (now - floorUntil).TotalSeconds;
                bool sameOrLowerFloor = floor > 0 && beforeDecrease <= floor;
                bool again = sameOrLowerFloor && floorSeconds > 0 && sinceFloorExpired >= 0 && sinceFloorExpired < floorSeconds;
                floorSeconds = again ? Math.Min(MaxFloorSeconds, floorSeconds * 2) : FirstFloorSeconds;
                floor = beforeDecrease;
                floorUntil = now.AddSeconds(floorSeconds);
                lastDecrease = DateTime.MinValue;
            }
            lastIncrease = lastChange = now;
            steadySince = DateTime.MinValue;
            return to;
        }

        private bool Blamed(DateTime now) =>
            lastDecrease > lastIncrease && (now - lastDecrease).TotalSeconds <= BlameSeconds;

        private double PeakDraw()
        {
            double peak = 0;
            for (int i = 0; i < drawCount; i++) peak = Math.Max(peak, draw[i]);
            return drawCount >= 8 ? peak : 0;
        }
    }
}
