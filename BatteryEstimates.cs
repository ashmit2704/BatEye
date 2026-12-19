using System;
using System.Collections.Generic;
using System.Linq;

internal sealed class BatteryEstimates
{
    private readonly Dictionary<string, History> histories =
        new Dictionary<string, History>(StringComparer.OrdinalIgnoreCase);

    internal void Update(List<Reading> rows, TimeSpan now)
    {
        foreach (var row in rows)
        {
            string key = row.Id + "\n" + row.Connection + "\n";
            if (row.Earbuds == null)
                row.TimeEstimate = Observe(key, row.Percent, row.Charging, row.LastKnown, row.OnExternalPower, now);
            else
            {
                row.LeftTimeEstimate = Observe(key + "L", row.Earbuds.Left, row.Earbuds.LeftCharging,
                    row.EarbudsLastKnown, false, now);
                row.RightTimeEstimate = Observe(key + "R", row.Earbuds.Right, row.Earbuds.RightCharging,
                    row.EarbudsLastKnown, false, now);
            }
        }
        foreach (string key in histories.Keys.ToArray())
        {
            History history = histories[key];
            if (now - history.LastSeen > TimeSpan.FromDays(7)) histories.Remove(key);
            else if (history.LastSeen != now) history.EndRun();
        }
    }

    internal void EndRuns()
    {
        foreach (History history in histories.Values) history.EndRun();
    }

    internal void EndRun(Reading row)
    {
        string prefix = row.Id + "\n" + row.Connection + "\n";
        foreach (string key in new[] { prefix, prefix + "L", prefix + "R" })
        {
            History history;
            if (histories.TryGetValue(key, out history)) history.EndRun();
        }
    }

    private string Observe(string key, int? percent, bool charging, bool stale, bool externalPower, TimeSpan now)
    {
        if (stale || !percent.HasValue || percent.Value < 0 || percent.Value > 100 || (externalPower && !charging))
            return null;

        History history;
        if (!histories.TryGetValue(key, out history))
            histories.Add(key, history = new History());
        double rate = history.Record(percent.Value, charging, now);
        if (rate <= 0) return null;
        return FormatDuration((charging ? 100 - percent.Value : percent.Value) / rate)
            + (charging ? " to full" : " left");
    }

    internal static string DisplayTime(string measured, int? percent, bool charging, bool stale,
        int fallbackHours, bool externalPower = false)
    {
        if (stale || !percent.HasValue) return "Unavailable";
        if (charging && percent.Value == 100) return "Fully charged";
        if (measured != null) return measured;
        if (charging) return "Learning rate";
        if (externalPower) return "Plugged in";
        return "~" + FormatDuration(percent.Value * fallbackHours * .6) + " left";
    }

    private static string FormatDuration(double minutes)
    {
        if (minutes <= 0) return "0m";
        if (minutes < 1) return "<1m";
        int rounded = (int)Math.Round(minutes);
        int hours = rounded / 60;
        int remainder = rounded % 60;
        if (hours >= 24)
            return hours % 24 == 0 ? hours / 24 + "d" : hours / 24 + "d " + hours % 24 + "h";
        if (hours == 0) return remainder + "m";
        return remainder == 0 ? hours + "h" : hours + "h " + remainder + "m";
    }

    private sealed class History
    {
        private readonly Queue<Transition> transitions = new Queue<Transition>();
        private readonly double[] rates = new double[2];
        private readonly TimeSpan[] learnedAt = new TimeSpan[2];
        private bool active, charging;
        private int furthestLevel;

        internal TimeSpan LastSeen { get; private set; }

        internal void EndRun()
        {
            active = false;
            transitions.Clear();
        }

        internal double Record(int percent, bool isCharging, TimeSpan now)
        {
            int mode = isCharging ? 1 : 0;
            int level = isCharging ? percent : -percent;
            TimeSpan gap = now - LastSeen;
            if (active && gap <= TimeSpan.Zero) return rates[mode];
            if (!active || charging != isCharging || gap > TimeSpan.FromMinutes(3) || level < furthestLevel - 2)
            {
                EndRun();
                active = true;
                charging = isCharging;
                furthestLevel = level;
            }
            else if (level > furthestLevel)
            {
                // Use the time between level crossings. The first observed level may
                // already be partway through a long plateau on a stepped battery gauge.
                transitions.Enqueue(new Transition(level, LastSeen + TimeSpan.FromTicks(gap.Ticks / 2)));
                if (transitions.Count > 9) transitions.Dequeue();
                var first = transitions.Peek();
                var last = transitions.Last();
                double minutes = (last.At - first.At).TotalMinutes;
                int change = last.Level - first.Level;
                if (minutes >= (isCharging ? 3 : 5) && change >= 2)
                {
                    rates[mode] = change / minutes;
                    learnedAt[mode] = now;
                }
                furthestLevel = level;
            }
            LastSeen = now;
            return now - learnedAt[mode] <= TimeSpan.FromDays(7) ? rates[mode] : 0;
        }
    }

    private struct Transition
    {
        internal readonly int Level;
        internal readonly TimeSpan At;

        internal Transition(int level, TimeSpan at)
        {
            Level = level;
            At = at;
        }
    }
}
