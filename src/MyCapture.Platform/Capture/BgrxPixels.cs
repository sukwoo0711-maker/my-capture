using System.Numerics;
using System.Runtime.InteropServices;

namespace MyCapture.Platform.Capture;

/// <summary>Converts packed desktop pixels without allocating another bitmap.</summary>
public static class BgrxPixels
{
    /// <summary>Set only the unused high byte of each BGRX pixel, producing opaque BGRA.</summary>
    public static void MakeOpaque(Span<uint> pixels)
    {
        int index = 0;
        if (Vector.IsHardwareAccelerated && pixels.Length >= Vector<uint>.Count)
        {
            var alpha = new Vector<uint>(0xff000000u);
            ref uint first = ref MemoryMarshal.GetReference(pixels);
            for (; index <= pixels.Length - Vector<uint>.Count; index += Vector<uint>.Count)
                (Vector.LoadUnsafe(ref first, (nuint)index) | alpha).StoreUnsafe(ref first, (nuint)index);
        }
        for (; index < pixels.Length; index++) pixels[index] |= 0xff000000u;
    }
}
