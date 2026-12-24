using Orisumi.Capture.Segments;

namespace Orisumi.Query;

public static class QueryExecution
{
    // Keep the token local to this read, including parallel scans. Consume lazy results inside the action.
    public static void Run(CancellationToken token, Action read)
    {
        token.ThrowIfCancellationRequested();
        var previous = SegmentDb.ReadCancellation.Value;
        SegmentDb.ReadCancellation.Value = token;
        try
        {
            read();
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error) when (token.IsCancellationRequested)
        {
            // SQLite reports an interrupted statement as SQLITE_INTERRUPT, possibly inside a parallel scan.
            throw new OperationCanceledException("读取中止或超时", error, token);
        }
        finally { SegmentDb.ReadCancellation.Value = previous; }
    }
}
