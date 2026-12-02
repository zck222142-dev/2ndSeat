using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SecondSeat.Services
{
    /// <summary>
    /// 2nd|Seat needs the PC's headroom for vision. Before driving can be turned on, this
    /// checks how busy the CPU is and whether known-heavy programs are open, and builds a
    /// warning list. Windows APIs only.
    /// </summary>
    public static class ResourceCheck
    {
        /// <summary>Process names (no .exe) that commonly eat CPU / GPU while gaming.</summary>
        private static readonly string[] HeavyPrograms =
        {
            "chrome", "msedge", "firefox", "brave", "opera",
            "obs64", "obs32", "streamlabs obs", "xsplit.core",
            "discord",
            "hauldeck",   // our own sibling app: fine to have, but it's one more thing running
        };

        public static IReadOnlyList<string> Warnings()
        {
            var warnings = new List<string>();

            double cpu = CpuBusyPercent(500);
            if (cpu > 70)
                warnings.Add($"CPU is already {cpu:0}% busy. Vision may not keep up.");

            var running = Process.GetProcesses()
                .Select(p => { try { return p.ProcessName; } catch { return null; } })
                .Where(n => n != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(n => HeavyPrograms.Contains(n, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (running.Count > 0)
                warnings.Add("Close these for best results: " + string.Join(", ", running));

            return warnings;
        }

        // ---- CPU load from GetSystemTimes (kernel32) ----

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME { public uint Low, High; public ulong Value => ((ulong)High << 32) | Low; }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

        private static double CpuBusyPercent(int sampleMs)
        {
            if (!GetSystemTimes(out var i1, out var k1, out var u1)) return 0;
            Thread.Sleep(sampleMs);
            if (!GetSystemTimes(out var i2, out var k2, out var u2)) return 0;
            double idle = i2.Value - i1.Value;
            double total = (k2.Value - k1.Value) + (u2.Value - u1.Value);   // kernel time includes idle
            return total <= 0 ? 0 : Math.Clamp(100 * (1 - idle / total), 0, 100);
        }
    }
}
