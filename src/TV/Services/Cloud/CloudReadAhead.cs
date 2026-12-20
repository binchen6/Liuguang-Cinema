namespace TV.Services.Cloud;

// Keep the two numeric choices on the wire. Profiles are convenient ways to
// set them together, never a third setting that conflicts with a manual edit.
internal static class CloudReadAhead
{
    internal const int MiB = 1024 * 1024;
    internal const int MaxConnections = 12;
    internal const int MaxChunkMiB = 16;
    internal const int DefaultConnections = 3;
    internal const int DefaultChunkMiB = 2;
    internal const int Custom = 3;
    internal static int Profile(int connections, int chunkMiB) => (connections, chunkMiB) switch
    {
        (2, 1) => 0,
        (DefaultConnections, DefaultChunkMiB) => 1,
        (8, 4) => 2,
        _ => Custom
    };
    internal static (int Connections, int ChunkMiB) Preset(int index) => index switch
    {
        0 => (2, 1),
        1 => (DefaultConnections, DefaultChunkMiB),
        2 => (8, 4),
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    // Leave room for a demanded block and nearby cached blocks. A large
    // requested block never multiplies the worker count into an unbounded queue.
    internal static int BlockSize(int connections, int requested, bool webDav = false)
    {
        var lanes = Math.Clamp(connections, 1, MaxConnections);
        var window = (webDav ? 16 : 32) * MiB;
        var limit = window / lanes / (256 * 1024) * (256 * 1024);
        return Math.Clamp(requested, 512 * 1024, Math.Min(limit, MaxChunkMiB * MiB));
    }
}
