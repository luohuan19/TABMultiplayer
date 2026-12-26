// Only the fields needed by the view codec. No game assemblies are loaded.
namespace TABMP.Sim;

internal static class Checksum
{
    internal struct Row
    {
        internal ulong Id;
        internal int Type;
        internal uint X, Y;
        internal int Extra;
    }

    internal sealed class Snapshot
    {
        internal long Tick { get; set; }
        internal ulong EntityHash { get; set; }
        internal Row[] Buf { get; set; }
        internal int Count { get; set; }
    }
}
