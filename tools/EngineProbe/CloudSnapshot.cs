using System.Collections.Generic;
using DXVision;

namespace TABMP.Sim;

// Only the private cloud writer's top-level, deep entity fields use this
// shortcut. Do not discard an object field just because a nested field was
// skipped. Lists and dictionaries propagate tag 9, ordinary objects do not.
internal static class CloudSnapshot
{
    internal static byte[] Field(object value)
    {
        // CSprite can reference thousands of atlas images. The ordinary
        // writer materializes every entry before rejecting the whole map.
        // Probe one actual leaf with that same writer, at the same depth.
        // An empty map, null-only lists or serializable images still use the
        // full writer, including its canonical dictionary ordering.
        if (value is Dictionary<int, Dictionary<int, List<DXAtlasImageInfo>>> atlas &&
            value.GetType() == typeof(Dictionary<int, Dictionary<int, List<DXAtlasImageInfo>>>))
        {
            foreach (var angles in atlas.Values)
            {
                if (angles == null) continue;
                if (angles.GetType() != typeof(Dictionary<int, List<DXAtlasImageInfo>>)) break;
                foreach (var images in angles.Values)
                {
                    if (images == null) continue;
                    if (images.GetType() != typeof(List<DXAtlasImageInfo>)) return DeepState.Bytes(value);
                    foreach (var image in images)
                    {
                        if (ReferenceEquals(image, null)) continue;
                        var leaf = DeepState.Bytes(image, 3);
                        if (leaf.Length == 1 && leaf[0] == 9) return leaf;
                        return DeepState.Bytes(value);
                    }
                }
            }
        }
        return DeepState.Bytes(value);
    }
}
