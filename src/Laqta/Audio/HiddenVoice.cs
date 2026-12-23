using System.Runtime.InteropServices;

namespace Laqta.Audio;

/// <summary>
/// Recovers game voice chat that Windows leaves out of per-process captures (Call of Duty does this):
/// it listens to the speakers, removes every app playing there, and passes on what is left.
/// </summary>
internal sealed class HiddenVoice : IAudioFeed
{
    private const int HopBytes = SpeakerResidue.Hop * CoreAudio.BytesPerFrame;
    private const int Cushion = HopBytes * 4;
    private const int MaxBacklog = HopBytes * 14;

    private sealed class App : IDisposable
    {
        public required CaptureStream Stream;
        public readonly SpeakerResidue.Source Source = new();
        public void Dispose() => Stream.Dispose();
    }

    private readonly CaptureStream _speakers;
    private readonly Dictionary<int, App> _apps = new();
    private volatile App[] _active = Array.Empty<App>();
    private readonly Thread _thread;
    private volatile bool _stop;
    private string? _error;

    public RingBuffer Ring { get; } = new(CoreAudio.SampleRate * CoreAudio.BytesPerFrame);
    public bool Failed => _error != null || _speakers.Failed;
    public string? Error => _error ?? _speakers.Error;

    public HiddenVoice(string deviceId)
    {
        _speakers = new CaptureStream(() => CoreAudio.ActivateRenderLoopback(deviceId), true);
        _thread = new Thread(Run) { IsBackground = true, Name = "Laqta hidden voice", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>The apps that have a sound session on these speakers right now.</summary>
    public void SetApps(IReadOnlyCollection<int> pids)
    {
        var gone = new List<App>();
        foreach (var (pid, app) in _apps.ToArray())
            if (app.Stream.Failed || !pids.Contains(pid)) { _apps.Remove(pid); gone.Add(app); }
        bool changed = gone.Count > 0;
        foreach (int pid in pids)
        {
            if (_apps.ContainsKey(pid)) continue;
            _apps[pid] = new App { Stream = new CaptureStream(() => CoreAudio.ActivateProcessLoopback(pid), true) };
            changed = true;
        }
        if (changed) _active = _apps.Values.ToArray();
        foreach (var app in gone) app.Dispose();
    }

    private void Run()
    {
        try
        {
            var residue = new SpeakerResidue();
            var bytes = new byte[HopBytes];
            var speakers = new float[SpeakerResidue.Hop * 2];
            var hop = new float[SpeakerResidue.Hop * 2];
            var sources = new List<SpeakerResidue.Source>();
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                while (!_stop)
                {
                    var apps = _active;
                    // The captures pace the work themselves, so there is no second clock to drift against.
                    int ready = _speakers.Ring.Available;
                    foreach (var a in apps) ready = Math.Max(ready, a.Stream.Ring.Available);
                    if (ready < Cushion + HopBytes) { Thread.Sleep(5); continue; }

                    Read(_speakers.Ring, bytes, speakers);
                    sources.Clear();
                    foreach (var a in apps)
                    {
                        Read(a.Stream.Ring, bytes, hop);
                        SpeakerResidue.Append(a.Source.Data, hop);
                        sources.Add(a.Source);
                    }
                    residue.Process(speakers, sources, hop);

                    var pcm = MemoryMarshal.Cast<byte, short>(bytes.AsSpan());
                    for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)Math.Clamp(hop[i] * 32768f, short.MinValue, short.MaxValue);
                    Ring.Write(pin.AddrOfPinnedObject(), bytes.Length, false);
                }
            }
            finally { pin.Free(); }
        }
        catch (Exception ex) { _error = ex.Message; }
    }

    private static void Read(RingBuffer ring, byte[] bytes, float[] dst)
    {
        int backlog = ring.Available;
        if (backlog > MaxBacklog) ring.Skip(backlog - Cushion - HopBytes);
        int got = ring.Read(bytes, bytes.Length);
        Array.Clear(bytes, got, bytes.Length - got);
        var pcm = MemoryMarshal.Cast<byte, short>(bytes.AsSpan());
        for (int i = 0; i < pcm.Length; i++) dst[i] = pcm[i] / 32768f;
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(1000);
        _speakers.Dispose();
        foreach (var app in _apps.Values) app.Dispose();
        _apps.Clear();
    }
}

/// <summary>Which speakers the game plays through, and which apps share them.</summary>
internal static class SpeakerSessions
{
    public sealed record Found(string DeviceId, HashSet<int> Apps);

    private const int MaxApps = 10;

    public static Found? ForGame(IReadOnlyCollection<int> gamePids, Dictionary<int, ProcessResolver.ProcInfo> procs)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        if (enumerator.EnumAudioEndpoints(0 /*eRender*/, 1 /*ACTIVE*/, out var devices) < 0) return null;
        string defaultId = "";
        if (enumerator.GetDefaultAudioEndpoint(0, 0, out var def) >= 0) def.GetId(out defaultId);

        Found? best = null;
        int bestRank = 0;
        devices.GetCount(out int n);
        for (int i = 0; i < n; i++)
        {
            if (devices.Item(i, out var device) < 0 || device.GetId(out string id) < 0) continue;
            var apps = new HashSet<int>();
            bool present = false, playing = false;
            foreach (var (pid, active) in Sessions(device))
            {
                int root = ProcessResolver.AppRoot(pid, procs);
                bool game = gamePids.Contains(root) || gamePids.Contains(pid);
                if (game) { present = true; playing |= active; }
                if (apps.Count < MaxApps || game) apps.Add(root);
            }
            int rank = !present ? 0 : (playing ? 2 : 1) * 2 + (id == defaultId ? 1 : 0);
            if (rank > bestRank) { bestRank = rank; best = new Found(id, apps); }
        }
        return best;
    }

    private static IEnumerable<(int Pid, bool Active)> Sessions(IMMDevice device)
    {
        var iid = typeof(IAudioSessionManager2).GUID;
        if (device.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out object unk) < 0) yield break;
        if (((IAudioSessionManager2)unk).GetSessionEnumerator(out var sessions) < 0) yield break;
        sessions.GetCount(out int n);
        for (int i = 0; i < n; i++)
        {
            if (sessions.GetSession(i, out var session) < 0) continue;
            session.GetState(out int state);
            if (state == 2 /*expired*/) continue;
            session.GetProcessId(out uint pid);
            if (pid != 0) yield return ((int)pid, state == 1);
        }
    }
}
