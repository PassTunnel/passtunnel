using System.Collections.Concurrent;
using System.Text;

namespace PassTunnel.App.Commands;

/// Writes on a thread of its own. A pipe is full after a few thousand letters, and then a write waits for whoever reads it, maybe for ever.
/// <param name="mayLeaveOut">What nobody reads is left out. Otherwise nobody is there any more once too much waits.</param>
/// <param name="most">So many letters can wait.</param>
internal sealed class LinesBehind : ILines
{
    private readonly BlockingCollection<string> lines = [];
    private readonly TaskCompletionSource written = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool mayLeaveOut;
    private readonly int most;
    private int waiting;
    private volatile bool isGone;

    public LinesBehind(Stream stream, bool mayLeaveOut, int most = 16 << 20)
    {
        (this.mayLeaveOut, this.most) = (mayLeaveOut, most);
        // It keeps no program from ending.
        new Thread(() => Write(stream)) { IsBackground = true, Name = "output" }.Start();
    }

    public bool IsGone => isGone;

    public void Add(string line)
    {
        if (isGone || lines.IsAddingCompleted) return;
        if (Volatile.Read(ref waiting) > most)
        {
            isGone = !mayLeaveOut;
            return;
        }
        Interlocked.Add(ref waiting, line.Length);
        lines.Add(line);
    }

    public Task End()
    {
        lines.CompleteAdding();
        return written.Task;
    }

    private void Write(Stream stream)
    {
        try
        {
            foreach (var line in lines.GetConsumingEnumerable())
            {
                stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
                stream.Flush();
                Interlocked.Add(ref waiting, -line.Length);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException) { isGone = true; }
        written.SetResult();
    }
}
