using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AnikiHelper.Services.InGameOverlay
{
    internal sealed class HardwareSample
    {
        public double? CpuUsage { get; set; }
        public double? GpuUsage { get; set; }
        public double? CpuTemp { get; set; }
        public double? GpuTemp { get; set; }
    }

    /// <summary>
    /// CPU / GPU usage and temperature for the in-game overlay, sampled on a background thread
    /// only while the overlay is open.
    ///  - CPU usage: "Processor Information \ % Processor Utility" (what Task Manager shows).
    ///  - GPU usage: busiest GPU's 3D engine, summed over processes ("GPU Engine" counters).
    ///  - GPU temperature: the adapter performance data Task Manager uses (D3DKMT, no admin).
    ///  - CPU temperature: Windows doesn't give this to normal apps. Read from LibreHardwareMonitor /
    ///    OpenHardwareMonitor when one is running, else the ACPI thermal zone if it looks real.
    /// </summary>
    internal sealed class HardwareMonitor : IDisposable
    {
        private readonly ILogger logger;
        private readonly object gate = new object();
        private CancellationTokenSource cts;
        private bool initialized;

        private PerformanceCounter cpuCounter;
        private readonly Dictionary<string, PerformanceCounter> gpuCounters = new Dictionary<string, PerformanceCounter>();
        private DateTime gpuInstancesUtc = DateTime.MinValue;
        private bool gpuCountersAvailable = true;

        private Func<double?> cpuTempSource;
        private DateTime cpuTempProbeUtc = DateTime.MinValue;
        private bool gpuTempAvailable = true;
        private DateTime lastTempUtc = DateTime.MinValue;
        private double? lastCpuTemp;
        private double? lastGpuTemp;

        public event Action<HardwareSample> Sampled;

        public HardwareMonitor(ILogger logger)
        {
            this.logger = logger;
        }

        public void Start()
        {
            lock (gate)
            {
                if (cts != null)
                {
                    return;
                }

                cts = new CancellationTokenSource();
                var token = cts.Token;
                Task.Run(() => Run(token));
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                cts?.Cancel();
                cts = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private void Run(CancellationToken token)
        {
            try
            {
                if (!initialized)
                {
                    initialized = true;
                    InitCpuCounter();
                }

                while (!token.IsCancellationRequested)
                {
                    var sample = new HardwareSample
                    {
                        CpuUsage = ReadCpuUsage(),
                        GpuUsage = ReadGpuUsage()
                    };

                    // Temperatures move slowly and the CPU one can mean a WMI query: every 2 s.
                    if (DateTime.UtcNow - lastTempUtc > TimeSpan.FromSeconds(2))
                    {
                        lastTempUtc = DateTime.UtcNow;
                        lastGpuTemp = ReadGpuTemp();
                        lastCpuTemp = ReadCpuTemp();
                    }

                    sample.CpuTemp = lastCpuTemp;
                    sample.GpuTemp = lastGpuTemp;

                    try { Sampled?.Invoke(sample); } catch { }
                    token.WaitHandle.WaitOne(1000);
                }
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Overlay][Hardware] Monitor stopped.");
            }
        }

        // ---------------------------------------------------------------- CPU usage

        private void InitCpuCounter()
        {
            try
            {
                cpuCounter = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", true);
                cpuCounter.NextValue();
                return;
            }
            catch
            {
                cpuCounter = null;
            }

            try
            {
                cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                cpuCounter.NextValue();
            }
            catch (Exception ex)
            {
                cpuCounter = null;
                logger?.Warn(ex, "[AnikiHelper][Overlay][Hardware] CPU usage counter unavailable.");
            }
        }

        private double? ReadCpuUsage()
        {
            try
            {
                return cpuCounter == null ? (double?)null : Clamp(cpuCounter.NextValue());
            }
            catch
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- GPU usage

        private double? ReadGpuUsage()
        {
            if (!gpuCountersAvailable)
            {
                return null;
            }

            try
            {
                if (DateTime.UtcNow - gpuInstancesUtc > TimeSpan.FromSeconds(5))
                {
                    gpuInstancesUtc = DateTime.UtcNow;
                    RefreshGpuInstances();
                }

                // Sum every process's 3D engine use per GPU; report the busiest GPU.
                var perAdapter = new Dictionary<string, double>();
                foreach (var kv in gpuCounters.ToList())
                {
                    float value;
                    try
                    {
                        value = kv.Value.NextValue();
                    }
                    catch
                    {
                        try { kv.Value.Dispose(); } catch { }
                        gpuCounters.Remove(kv.Key);
                        continue;
                    }

                    var luid = AdapterKey(kv.Key);
                    double sum;
                    perAdapter.TryGetValue(luid, out sum);
                    perAdapter[luid] = sum + value;
                }

                return perAdapter.Count == 0 ? 0 : Clamp(perAdapter.Values.Max());
            }
            catch (Exception ex)
            {
                gpuCountersAvailable = false;
                logger?.Warn(ex, "[AnikiHelper][Overlay][Hardware] GPU usage counters unavailable.");
                return null;
            }
        }

        private void RefreshGpuInstances()
        {
            var category = new PerformanceCounterCategory("GPU Engine");
            var names = new HashSet<string>(category.GetInstanceNames()
                .Where(n => n.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase)));

            foreach (var gone in gpuCounters.Keys.Where(k => !names.Contains(k)).ToList())
            {
                try { gpuCounters[gone].Dispose(); } catch { }
                gpuCounters.Remove(gone);
            }

            foreach (var name in names)
            {
                if (gpuCounters.ContainsKey(name))
                {
                    continue;
                }

                try
                {
                    var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", name, true);
                    counter.NextValue();
                    gpuCounters[name] = counter;
                }
                catch
                {
                }
            }
        }

        private static string AdapterKey(string instance)
        {
            // "pid_1234_luid_0x00000000_0x0000C1E2_phys_0_eng_0_engtype_3D"
            var start = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            var end = instance.IndexOf("_phys", StringComparison.OrdinalIgnoreCase);
            return start >= 0 && end > start ? instance.Substring(start, end - start) : string.Empty;
        }

        // ---------------------------------------------------------------- GPU temperature

        private const int KmtqaitypeAdapterPerfData = 62;

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ADAPTERINFO
        {
            public uint hAdapter;
            public uint LuidLow;
            public int LuidHigh;
            public uint NumOfSources;
            public int bPrecisePresentRegionsPreferred;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ENUMADAPTERS2
        {
            public uint NumAdapters;
            public IntPtr pAdapters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_QUERYADAPTERINFO
        {
            public uint hAdapter;
            public int Type;
            public IntPtr pPrivateDriverData;
            public uint PrivateDriverDataSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_CLOSEADAPTER
        {
            public uint hAdapter;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ADAPTER_PERFDATA
        {
            public uint PhysicalAdapterIndex;
            public ulong MemoryFrequency;
            public ulong MaxMemoryFrequency;
            public ulong MaxMemoryFrequencyOC;
            public ulong MemoryBandwidth;
            public ulong PCIEBandwidth;
            public uint FanRPM;
            public uint Power;
            public uint Temperature; // tenths of a degree C
            public byte PowerStateOverride;
        }

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 args);

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO args);

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER args);

        private double? ReadGpuTemp()
        {
            if (!gpuTempAvailable)
            {
                return null;
            }

            try
            {
                var list = new D3DKMT_ENUMADAPTERS2();
                if (D3DKMTEnumAdapters2(ref list) != 0 || list.NumAdapters == 0)
                {
                    return null;
                }

                var infoSize = Marshal.SizeOf(typeof(D3DKMT_ADAPTERINFO));
                var perfSize = Marshal.SizeOf(typeof(D3DKMT_ADAPTER_PERFDATA));
                var infos = Marshal.AllocHGlobal(infoSize * (int)list.NumAdapters);
                var perfPtr = Marshal.AllocHGlobal(perfSize);
                try
                {
                    list.pAdapters = infos;
                    if (D3DKMTEnumAdapters2(ref list) != 0)
                    {
                        return null;
                    }

                    double? best = null;
                    for (var i = 0; i < list.NumAdapters; i++)
                    {
                        var info = (D3DKMT_ADAPTERINFO)Marshal.PtrToStructure(infos + i * infoSize, typeof(D3DKMT_ADAPTERINFO));
                        try
                        {
                            Marshal.StructureToPtr(new D3DKMT_ADAPTER_PERFDATA(), perfPtr, false);
                            var query = new D3DKMT_QUERYADAPTERINFO
                            {
                                hAdapter = info.hAdapter,
                                Type = KmtqaitypeAdapterPerfData,
                                pPrivateDriverData = perfPtr,
                                PrivateDriverDataSize = (uint)perfSize
                            };

                            if (D3DKMTQueryAdapterInfo(ref query) == 0)
                            {
                                var perf = (D3DKMT_ADAPTER_PERFDATA)Marshal.PtrToStructure(perfPtr, typeof(D3DKMT_ADAPTER_PERFDATA));
                                var celsius = perf.Temperature / 10.0;
                                // Integrated / basic display adapters report 0.
                                if (celsius > 5 && celsius < 130 && (!best.HasValue || celsius > best.Value))
                                {
                                    best = celsius;
                                }
                            }
                        }
                        finally
                        {
                            var close = new D3DKMT_CLOSEADAPTER { hAdapter = info.hAdapter };
                            try { D3DKMTCloseAdapter(ref close); } catch { }
                        }
                    }

                    return best;
                }
                finally
                {
                    Marshal.FreeHGlobal(infos);
                    Marshal.FreeHGlobal(perfPtr);
                }
            }
            catch (Exception ex)
            {
                gpuTempAvailable = false; // older Windows / driver without the API
                logger?.Warn(ex, "[AnikiHelper][Overlay][Hardware] GPU temperature unavailable.");
                return null;
            }
        }

        // ---------------------------------------------------------------- CPU temperature

        private double? ReadCpuTemp()
        {
            if (cpuTempSource != null)
            {
                var value = SafeRead(cpuTempSource);
                if (value.HasValue)
                {
                    return value;
                }

                cpuTempSource = null; // e.g. the sensor app was closed
            }

            // Look for a working source now and then (a sensor app might be started later).
            if (DateTime.UtcNow - cpuTempProbeUtc < TimeSpan.FromSeconds(30))
            {
                return null;
            }

            cpuTempProbeUtc = DateTime.UtcNow;
            foreach (var source in new Func<double?>[]
            {
                () => ReadSensorAppCpuTemp(@"root\LibreHardwareMonitor"),
                () => ReadSensorAppCpuTemp(@"root\OpenHardwareMonitor"),
                ReadThermalZoneTemp,
                ReadAcpiThermalTemp
            })
            {
                var value = SafeRead(source);
                if (value.HasValue)
                {
                    cpuTempSource = source;
                    logger?.Info("[AnikiHelper][Overlay][Hardware] CPU temperature source found: " + value.Value.ToString("0.0") + " C");
                    return value;
                }
            }

            return null;
        }

        private static double? SafeRead(Func<double?> read)
        {
            try
            {
                return read();
            }
            catch
            {
                return null;
            }
        }

        private static double? ReadSensorAppCpuTemp(string scope)
        {
            using (var searcher = new ManagementObjectSearcher(scope,
                "SELECT Name, Value, Identifier FROM Sensor WHERE SensorType='Temperature'"))
            {
                double? package = null;
                double? anyCore = null;
                foreach (ManagementObject sensor in searcher.Get())
                {
                    using (sensor)
                    {
                        var id = (sensor["Identifier"] as string ?? string.Empty).ToLowerInvariant();
                        if (!id.Contains("cpu"))
                        {
                            continue;
                        }

                        var name = (sensor["Name"] as string ?? string.Empty).ToLowerInvariant();
                        var value = Convert.ToDouble(sensor["Value"]);
                        if (value <= 0 || value > 130)
                        {
                            continue;
                        }

                        if (name.Contains("package") || name.Contains("tctl") || name.Contains("tdie"))
                        {
                            package = Math.Max(package ?? 0, value);
                        }
                        else if (name.Contains("core") || name.Contains("cpu"))
                        {
                            anyCore = Math.Max(anyCore ?? 0, value);
                        }
                    }
                }

                return package ?? anyCore;
            }
        }

        private static double? ReadThermalZoneTemp()
        {
            using (var searcher = new ManagementObjectSearcher(@"root\cimv2",
                "SELECT HighPrecisionTemperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
            {
                double? best = null;
                foreach (ManagementObject zone in searcher.Get())
                {
                    using (zone)
                    {
                        var celsius = Convert.ToDouble(zone["HighPrecisionTemperature"]) / 10.0 - 273.15;
                        if (best == null || celsius > best.Value)
                        {
                            best = celsius;
                        }
                    }
                }

                // Many boards report a fixed ~28 C here; only trust a plausible CPU reading.
                return best.HasValue && best.Value > 30 && best.Value < 115 ? best : null;
            }
        }

        private static double? ReadAcpiThermalTemp()
        {
            using (var searcher = new ManagementObjectSearcher(@"root\WMI",
                "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
            {
                double? best = null;
                foreach (ManagementObject zone in searcher.Get())
                {
                    using (zone)
                    {
                        var celsius = Convert.ToDouble(zone["CurrentTemperature"]) / 10.0 - 273.15;
                        if (best == null || celsius > best.Value)
                        {
                            best = celsius;
                        }
                    }
                }

                return best.HasValue && best.Value > 30 && best.Value < 115 ? best : null;
            }
        }

        private static double Clamp(double value)
        {
            return Math.Max(0, Math.Min(100, value));
        }
    }
}
