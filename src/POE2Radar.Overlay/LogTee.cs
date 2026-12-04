using System.Text;

namespace POE2Radar.Overlay;

/// <summary>Forwards console output unchanged and keeps the last <see cref="Capacity"/> lines for the
/// dashboard's Control Center (so the console window is optional).</summary>
internal sealed class LogTee(TextWriter inner, bool isError) : TextWriter
{
    private const int Capacity = 200;
    private static readonly Queue<string> Lines = new();
    private readonly StringBuilder _line = new();

    public override Encoding Encoding => inner.Encoding;

    public static void Install()
    {
        Console.SetOut(Synchronized(new LogTee(Console.Out, false)));
        Console.SetError(Synchronized(new LogTee(Console.Error, true)));
    }

    public static string[] Recent()
    {
        lock (Lines) return Lines.ToArray();
    }

    public override void Write(char value)
    {
        inner.Write(value);
        if (value == '\n') Flush(_line);
        else if (value != '\r') _line.Append(value);
    }

    public override void Write(string? value)
    {
        inner.Write(value);
        foreach (var c in value ?? "")
            if (c == '\n') Flush(_line);
            else if (c != '\r') _line.Append(c);
    }

    private void Flush(StringBuilder sb)
    {
        if (sb.Length == 0) return;
        var text =$"{DateTime.Now:HH:mm:ss} {(isError ? "! " : "")}{sb}";
        sb.Clear();
        lock (Lines)
        {
            Lines.Enqueue(text);
            while (Lines.Count > Capacity) Lines.Dequeue();
        }
    }
}
