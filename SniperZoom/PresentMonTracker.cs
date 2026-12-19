using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SniperZoom;

internal sealed class PresentMonTracker : IDisposable
{
    private readonly object _gate = new();
    private Process? _process;
    private int _processId;
    private int _intervalColumn = -1;
    private readonly Queue<double> _intervals = new();
    private double _fps;
    private DateTime _lastAttempt = DateTime.MinValue;
    private bool _disposed;

    public event Action<double>? FpsUpdated;
    public double Fps { get { lock (_gate) return _fps; } }

    public bool Start(int processId)
    {
        if (_disposed || processId <= 0) return false;
        lock (_gate)
        {
            if (_processId == processId && _process is { HasExited: false }) return true;
        }
        // Stop the previous target immediately when focus changes; cooldown only
        // prevents repeatedly spawning a failing PresentMon process for one target.
        Stop();
        lock (_gate)
        {
            if (DateTime.UtcNow - _lastAttempt < TimeSpan.FromSeconds(4)) return false;
            _lastAttempt = DateTime.UtcNow;
        }
        string exe = Path.Combine(AppContext.BaseDirectory, "PresentMon.exe");
        if (!File.Exists(exe)) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--process_id {processId} --output_stdout --no_console_stats",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += OnOutput;
            proc.Exited += (_, _) => ResetIfCurrent(proc);
            if (!proc.Start()) { proc.Dispose(); return false; }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            lock (_gate)
            {
                if (_disposed) { try { proc.Kill(true); } catch { } proc.Dispose(); return false; }
                _process = proc;
                _processId = processId;
                _intervalColumn = -1;
                _intervals.Clear();
                _fps = 0;
            }
            return true;
        }
        catch { return false; }
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data)) return;
        double? updated = null;
        lock (_gate)
        {
            if (_disposed) return;
            string[] fields = e.Data.Split(',');
            if (_intervalColumn < 0)
            {
                int displayColumn = -1;
                int presentColumn = -1;
                for (int i = 0; i < fields.Length; i++)
                {
                    string name = fields[i].Trim();
                    if (name.Equals("MsBetweenDisplayChange", StringComparison.OrdinalIgnoreCase)) displayColumn = i;
                    if (name.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase)) presentColumn = i;
                }
                // Prefer frames actually displayed; fall back to app Present cadence if unavailable.
                _intervalColumn = displayColumn >= 0 ? displayColumn : presentColumn;
                return;
            }
            if (_intervalColumn >= fields.Length ||
                !double.TryParse(fields[_intervalColumn].Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double ms) || ms <= 0 || ms > 1000) return;
            _intervals.Enqueue(ms);
            while (_intervals.Count > 30) _intervals.Dequeue();
            _fps = 1000.0 / _intervals.Average();
            updated = _fps;
        }
        if (updated.HasValue) FpsUpdated?.Invoke(updated.Value);
    }

    private void ResetIfCurrent(Process proc)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, proc)) return;
            _process = null;
            _processId = 0;
            _fps = 0;
            _intervals.Clear();
        }
        try { proc.Dispose(); } catch { }
        FpsUpdated?.Invoke(0);
    }

    public void Stop()
    {
        Process? old;
        lock (_gate)
        {
            old = _process;
            _process = null;
            _processId = 0;
            _fps = 0;
            _intervalColumn = -1;
            _intervals.Clear();
        }
        if (old != null)
        {
            try { old.OutputDataReceived -= OnOutput; old.Kill(true); } catch { }
            try { old.Dispose(); } catch { }
        }
        FpsUpdated?.Invoke(0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}