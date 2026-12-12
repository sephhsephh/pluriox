using System.Runtime.InteropServices;

namespace Pluriox;

public enum OptimizeProfile { Off, Balanced, MaxSavings, Custom }
public enum PriorityLevel { Normal, BelowNormal, Low }

/// <summary>Everything the optimizer can do to alt clients. Presets fill these in; Custom lets you edit them.</summary>
public sealed class OptimizerSettings
{
    public OptimizeProfile Profile { get; set; } = OptimizeProfile.Off;

    /// <summary>FPS cap written to Roblox's settings before an alt launches. 0 = leave alone.</summary>
    public int FpsCap { get; set; } = 30;
    /// <summary>Lowest graphics quality for alts (written before launch).</summary>
    public bool LowGraphics { get; set; } = true;
    public PriorityLevel Priority { get; set; } = PriorityLevel.BelowNormal;
    /// <summary>Windows "Efficiency mode" (EcoQoS): runs the client on slow, power-saving cores/clocks.</summary>
    public bool EfficiencyMode { get; set; }
    /// <summary>Periodically pushes idle memory out of RAM so more clients fit.</summary>
    public bool TrimMemory { get; set; }
    public int TrimEveryMinutes { get; set; } = 3;
    public bool MuteAlts { get; set; } = true;
    /// <summary>Keeps alts off the first half of your CPU threads, so your main game and PC stay smooth.</summary>
    public bool LimitCores { get; set; }
    /// <summary>Also optimize Roblox clients that weren't started from Pluriox.</summary>
    public bool IncludeUnknown { get; set; }
    /// <summary>Also optimize your ★ main account (off by default, so your main stays at full quality).</summary>
    public bool OptimizeMain { get; set; }

    /// <summary>Your own graphics values, restored before the main account launches.</summary>
    public GraphicsProfile? MainGraphics { get; set; }

    public bool Enabled => Profile != OptimizeProfile.Off;

    public void ApplyPreset(OptimizeProfile p)
    {
        Profile = p;
        switch (p)
        {
            case OptimizeProfile.Balanced:
                FpsCap = 30; LowGraphics = true; Priority = PriorityLevel.BelowNormal;
                EfficiencyMode = false; TrimMemory = false; MuteAlts = true; LimitCores = false;
                break;
            case OptimizeProfile.MaxSavings:
                FpsCap = 15; LowGraphics = true; Priority = PriorityLevel.BelowNormal;
                EfficiencyMode = true; TrimMemory = true; TrimEveryMinutes = 3; MuteAlts = true; LimitCores = false;
                break;
        }
    }

    /// <summary>The graphics profile alts should start with.</summary>
    public GraphicsProfile AltGraphics(GraphicsProfile current) => new(
        FpsCap > 0 ? FpsCap : current.FramerateCap,
        LowGraphics ? 1 : current.SavedQualityLevel,
        LowGraphics ? 1 : current.GraphicsQualityLevel);

    /// <summary>
    /// Picks a preset from the PC's specs: weaker PCs (or AFK mode) get maximum savings so more
    /// clients fit; strong PCs get Balanced so alts stay responsive.
    /// </summary>
    public static OptimizeProfile Recommend(PcSpecs specs, bool afkMode) =>
        afkMode || specs.TotalRamMb < 15000 || specs.LogicalCores <= 6 || specs.GpuVramMb is > 0 and < 3000
            ? OptimizeProfile.MaxSavings
            : OptimizeProfile.Balanced;
}

/// <summary>Applies and reverts per-process optimizations. Safe to call repeatedly.</summary>
public sealed class Optimizer
{
    private sealed class State
    {
        public bool Touched, Muted, MuteConfirmed;
        public DateTime LastTrim = DateTime.MinValue, LastMuteTry = DateTime.MinValue;
        public string Signature = "";
    }

    private readonly Dictionary<int, State> _state = [];

    /// <summary>Most recent problem (e.g. Windows denied access), or null.</summary>
    public string? LastError { get; private set; }

    public bool IsOptimized(int pid) => _state.TryGetValue(pid, out var s) && s.Touched;

    /// <summary>Brings every client in line with the settings. Alts get optimized; everything else is restored.</summary>
    public void Sync(IEnumerable<(int Pid, bool Optimize)> clients, OptimizerSettings s)
    {
        var live = new HashSet<int>();
        foreach (var (pid, optimize) in clients)
        {
            live.Add(pid);
            if (!_state.TryGetValue(pid, out var st)) _state[pid] = st = new State();

            if (optimize && s.Enabled) Apply(pid, st, s);
            else if (st.Touched) Revert(pid, st);
        }
        foreach (int dead in _state.Keys.Where(k => !live.Contains(k)).ToList()) _state.Remove(dead);
    }

    private void Apply(int pid, State st, OptimizerSettings s)
    {
        string sig = $"{s.Priority}|{s.EfficiencyMode}|{s.LimitCores}";
        if (st.Signature != sig || !st.Touched)
        {
            WithProcess(pid, h =>
            {
                Native.SetPriorityClass(h, s.Priority switch
                {
                    PriorityLevel.Low => Native.IDLE_PRIORITY_CLASS,
                    PriorityLevel.BelowNormal => Native.BELOW_NORMAL_PRIORITY_CLASS,
                    _ => Native.NORMAL_PRIORITY_CLASS,
                });
                SetEfficiency(h, s.EfficiencyMode);
                Native.SetProcessAffinityMask(h, s.LimitCores ? UpperHalfMask() : AllCoresMask());
            });
            st.Signature = sig;
            st.Touched = true;
        }

        if (s.TrimMemory && DateTime.Now - st.LastTrim > TimeSpan.FromMinutes(Math.Max(1, s.TrimEveryMinutes)))
        {
            WithProcess(pid, h => Native.EmptyWorkingSet(h));
            st.LastTrim = DateTime.Now;
        }

        // Audio sessions appear a few seconds after launch, so keep trying until one is found.
        if (s.MuteAlts != st.Muted || (s.MuteAlts && !st.MuteConfirmed && DateTime.Now - st.LastMuteTry > TimeSpan.FromSeconds(8)))
        {
            st.MuteConfirmed = AudioSessions.SetMute(pid, s.MuteAlts);
            st.Muted = s.MuteAlts;
            st.LastMuteTry = DateTime.Now;
        }
    }

    private void Revert(int pid, State st)
    {
        WithProcess(pid, h =>
        {
            Native.SetPriorityClass(h, Native.NORMAL_PRIORITY_CLASS);
            SetEfficiency(h, false);
            Native.SetProcessAffinityMask(h, AllCoresMask());
        });
        if (st.Muted) AudioSessions.SetMute(pid, false);
        _state[pid] = new State();
    }

    private void WithProcess(int pid, Action<IntPtr> action)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_SET_INFORMATION | Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_SET_QUOTA, false, pid);
        if (h == IntPtr.Zero)
        {
            LastError = $"Windows denied access to Roblox (PID {pid}, error {Marshal.GetLastWin32Error()}).";
            return;
        }
        try { action(h); LastError = null; }
        finally { Native.CloseHandle(h); }
    }

    private static void SetEfficiency(IntPtr h, bool on)
    {
        var state = new Native.PROCESS_POWER_THROTTLING_STATE
        {
            Version = Native.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = on ? Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0, // 0 = let Windows decide
            StateMask = on ? Native.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0,
        };
        Native.SetProcessInformation(h, Native.ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf(state));
    }

    private static UIntPtr AllCoresMask()
    {
        int n = Math.Min(Environment.ProcessorCount, 64);
        return n >= 64 ? UIntPtr.MaxValue : (UIntPtr)((1UL << n) - 1);
    }

    private static UIntPtr UpperHalfMask()
    {
        int n = Math.Min(Environment.ProcessorCount, 64);
        if (n < 4) return AllCoresMask();
        ulong all = n >= 64 ? ulong.MaxValue : (1UL << n) - 1;
        ulong lower = (1UL << (n / 2)) - 1;
        return (UIntPtr)(all & ~lower);
    }
}
