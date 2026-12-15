using System;
using System.Collections.Generic;
using System.Globalization;

namespace Contra.DevSync
{
    public sealed class UpdateProgress
    {
        public string Stage, Detail;
        public long Completed;
        public long? Total;
        /// <summary>Set while files are being read: Completed and Total are then bytes rather than files.</summary>
        public bool IsTransfer;
        public double? BytesPerSecond, SecondsRemaining;

        public int? Percent { get { return Total > 0 ? (int?)Math.Min(100, Math.Max(0, 100.0 * Completed / Total.Value)) : null; } }
    }

    public static class ProgressReporting
    {
        public static void Stage(this Action<UpdateProgress> report, string name, long completed = 0, long? total = null)
        {
            report(new UpdateProgress { Stage = name, Completed = completed, Total = total });
        }
    }

    /// <summary>Works out speed and time left from the last five seconds of a transfer.</summary>
    public sealed class TransferMeter
    {
        private readonly Queue<KeyValuePair<double, long>> samples = new Queue<KeyValuePair<double, long>>();

        public TransferMeter() { samples.Enqueue(new KeyValuePair<double, long>(0, 0)); }

        public UpdateProgress Sample(string stage, long bytes, long total, double seconds)
        {
            while (samples.Count > 1 && seconds - samples.Peek().Key > 5) samples.Dequeue();
            var start = samples.Peek();
            double elapsed = seconds - start.Key;
            double? speed = elapsed >= 0.5 ? (double?)((bytes - start.Value) / elapsed) : null;
            samples.Enqueue(new KeyValuePair<double, long>(seconds, bytes));
            return new UpdateProgress
            {
                Stage = stage,
                IsTransfer = true,
                Completed = bytes,
                Total = total,
                BytesPerSecond = speed,
                SecondsRemaining = speed > 0 ? (total - bytes) / speed : null
            };
        }

        public static string Megabytes(double bytes, string format = "0.0") { return (bytes / 1048576.0).ToString(format, CultureInfo.InvariantCulture) + " MB"; }

        public static string TimeLeft(double? seconds)
        {
            if (!seconds.HasValue) return "Calculating...";
            long n = (long)Math.Ceiling(Math.Max(0, seconds.Value));
            return n >= 3600 ? string.Format("~{0}h {1:00}m", n / 3600, n % 3600 / 60) : n >= 60 ? string.Format("~{0}m {1:00}s", n / 60, n % 60) : "~" + n + "s";
        }
    }
}
