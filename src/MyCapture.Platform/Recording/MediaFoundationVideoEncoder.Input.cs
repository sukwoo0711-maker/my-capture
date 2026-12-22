using System.Runtime.InteropServices;

namespace MyCapture.Platform.Recording;

public sealed partial class MediaFoundationVideoEncoder
{
    // As many as the converter usually has in hand, and one to write into.
    private const int MaxInputs = 4;

    private readonly List<InputBuffer> _inputs = [];

    /// <summary>The picture written last, which a repeated frame sends again with its own time.</summary>
    private InputBuffer? _lastInput;

    /// <summary>
    /// Memory for the next picture: a buffer the writer has finished with, or a new one. Windows
    /// maps and clears a new one page by page as it is filled, 20 MB for every frame of a
    /// 3440x1440 recording.
    /// </summary>
    private InputBuffer TakeInput(uint bytes)
    {
        foreach (InputBuffer input in _inputs)
        {
            if (input.IsFree)
            {
                return input;
            }
        }

        if (_inputs.Count == MaxInputs)
        {
            // The writer is behind. It keeps the oldest one for as long as it needs it.
            _inputs[0].Dispose();
            _inputs.RemoveAt(0);
        }

        var created = new InputBuffer(bytes);
        _inputs.Add(created);
        return created;
    }

    private void ReleaseInputs()
    {
        _lastInput = null;
        foreach (InputBuffer input in _inputs)
        {
            input.Dispose();
        }

        _inputs.Clear();
    }

    /// <summary>
    /// A Media Foundation buffer that is written more than once. The converter and the encoder read
    /// it on their own threads and hold a reference for as long as they do, so it is free again when
    /// the references of this object are the only ones left.
    /// </summary>
    private sealed class InputBuffer : IDisposable
    {
        private readonly IntPtr _unknown;
        private readonly int _ownReferences;

        internal InputBuffer(uint bytes)
        {
            Check(MFCreateMemoryBuffer(bytes, out IMFMediaBuffer buffer), nameof(MFCreateMemoryBuffer));
            Buffer = buffer;
            Check(buffer.SetCurrentLength(bytes), nameof(IMFMediaBuffer.SetCurrentLength));
            _unknown = Marshal.GetIUnknownForObject(buffer);
            _ownReferences = CountReferences();
        }

        internal IMFMediaBuffer Buffer { get; }

        internal bool IsFree => CountReferences() == _ownReferences;

        public void Dispose()
        {
            Marshal.Release(_unknown);
            Marshal.ReleaseComObject(Buffer);
        }

        private int CountReferences()
        {
            Marshal.AddRef(_unknown);
            return Marshal.Release(_unknown);
        }
    }
}
