using System;
using System.Diagnostics;
using System.IO;

namespace TrayTodo;

/// <summary>
/// Frame cadence of a drag. With TRAYTODO_DRAGSTATS=1 each drag appends one line to
/// %TEMP%\traytodo-drag.txt: frames per second, mouse moves per second, and the longest frame gap.
/// Otherwise it only counts (no I/O).
/// </summary>
sealed class DragStats
{
    static readonly bool Enabled = Environment.GetEnvironmentVariable("TRAYTODO_DRAGSTATS") == "1";

    readonly Stopwatch _clock = new();
    int _frames;
    double _maxGap;
    public int MouseMoves;

    public void Start()
    {
        _frames = 0;
        _maxGap = 0;
        MouseMoves = 0;
        _clock.Restart();
    }

    public void Frame(double dt)
    {
        _frames++;
        if (dt > _maxGap) _maxGap = dt;
    }

    public void Finish(string renderMode)
    {
        _clock.Stop();
        if (!Enabled || _clock.Elapsed.TotalSeconds < 0.3) return;
        var s = _clock.Elapsed.TotalSeconds;
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "traytodo-drag.txt"),
                $"{DateTime.Now:HH:mm:ss} {renderMode,-12} {s,5:N1}s  frames {_frames / s,5:N0}/s  " +
                $"mouse moves {MouseMoves / s,5:N0}/s  longest gap {_maxGap * 1000,4:N0} ms" + Environment.NewLine);
        }
        catch (IOException) { }
    }
}
