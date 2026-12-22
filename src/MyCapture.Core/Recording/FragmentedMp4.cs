using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using Microsoft.Win32.SafeHandles;

namespace MyCapture.Core.Recording;

/// <summary>What <see cref="FragmentedMp4.MakeOrdinary"/> found in the file.</summary>
public enum FragmentedMp4Outcome
{
    /// <summary>An MP4 that has its index, or a layout this cannot index. The file was not changed.</summary>
    Ordinary,

    /// <summary>
    /// An ordinary MP4 that was cut off before its only index was written, so nothing in it can be
    /// played. The file was not changed.
    /// </summary>
    Unfinished,

    /// <summary>A fragmented MP4 cut off before its first fragment was complete: it holds no frame.</summary>
    Empty,

    /// <summary>The file is an ordinary MP4 now and holds every complete fragment.</summary>
    Converted,
}

/// <summary>
/// Turns the fragmented MP4 a recording is written as into an ordinary MP4, in place.
/// </summary>
/// <remarks>
/// <para>
/// An ordinary MP4 gets its only index when it is completed; without it nothing can be played. A
/// recording is therefore written in fragments, each with its own small index, so a file cut off
/// by a crash or a power failure still holds everything up to its last complete fragment. Players,
/// editors and Explorer work best with one index for the whole file, which is what this adds.
/// </para>
/// <para>
/// No media is read, moved or copied. The index of all fragments (<c>moov</c>) is appended to the
/// file and flushed; then one small write turns the header that preceded the fragments into the
/// start of a single <c>mdat</c> spanning all of them, their own headers included. The file can be
/// read as a fragmented MP4 until that write and as an ordinary one after it, and an interrupted
/// conversion can simply run again.
/// </para>
/// </remarks>
public static class FragmentedMp4
{
    private const uint Movie = 0x6D6F6F76; // moov
    private const uint MovieHeader = 0x6D766864; // mvhd
    private const uint MovieExtends = 0x6D766578; // mvex
    private const uint TrackDefaults = 0x74726578; // trex
    private const uint TrackBox = 0x7472616B; // trak
    private const uint TrackHeader = 0x746B6864; // tkhd
    private const uint Media = 0x6D646961; // mdia
    private const uint MediaHeader = 0x6D646864; // mdhd
    private const uint MediaInformation = 0x6D696E66; // minf
    private const uint SampleTable = 0x7374626C; // stbl
    private const uint SampleDescription = 0x73747364; // stsd
    private const uint Fragment = 0x6D6F6F66; // moof
    private const uint TrackFragment = 0x74726166; // traf
    private const uint TrackFragmentHeader = 0x74666864; // tfhd
    private const uint TrackRun = 0x7472756E; // trun
    private const uint MediaData = 0x6D646174; // mdat
    private const uint DownloadInfo = 0x7064696E; // pdin

    private const uint NonSyncSample = 0x00010000;

    // Headers are a few hundred bytes; a longer one is not something the encoder wrote.
    private const int MaximumHeaderBytes = 16 * 1024 * 1024;

    // Compressed video cannot hold this many zero bytes in a row; space the disk never received does.
    private const int UnwrittenRun = 32;

    /// <param name="path">The recording, which no one else may be writing.</param>
    /// <param name="interrupted">
    /// The file was cut off rather than completed: leave out fragments at its end whose frames never
    /// reached the disk. After a power failure a file can have its full length without its last seconds.
    /// </param>
    public static FragmentedMp4Outcome MakeOrdinary(string path, bool interrupted = false)
    {
        using SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        long length = RandomAccess.GetLength(file);

        // Everything before the media: ftyp, uuid, pdin and the moov without any samples.
        long mediaStart = -1;
        long position = 0;
        byte[]? movie = null;
        bool media = false;
        while (movie is null)
        {
            bool complete = TryReadBox(file, position, length, out Box box);
            media |= box.Type == MediaData;
            if (!complete)
            {
                return media ? FragmentedMp4Outcome.Unfinished : FragmentedMp4Outcome.Empty;
            }

            if (box.Type is DownloadInfo or Movie && mediaStart < 0)
            {
                mediaStart = box.Start;
            }

            if (box.Type == Movie)
            {
                movie = ReadHeader(file, box);
            }

            position = box.End;
        }

        // An ordinary MP4 has its index behind the media, or in front of it without fragments.
        if (media || ReadTracks(movie) is not { } tracks)
        {
            return FragmentedMp4Outcome.Ordinary;
        }

        List<(Box Header, Box Media)> fragments = FindFragments(file, position, length);
        if (fragments.Count == 0)
        {
            return FragmentedMp4Outcome.Empty;
        }

        // Data reaches the disk in the order it was written, so only the end can be missing.
        while (interrupted && fragments.Count > 0 && !HasItsMedia(file, fragments[^1], tracks))
        {
            fragments.RemoveAt(fragments.Count - 1);
        }

        foreach ((Box header, Box frames) in fragments)
        {
            AddFragment(ReadRuns(file, header, frames, tracks));
        }

        if (!tracks.Exists(track => track.Sizes.Count > 0))
        {
            return FragmentedMp4Outcome.Empty;
        }

        byte[] index = BuildMovie(movie, tracks);
        try
        {
            RandomAccess.Write(file, index, length);
        }
        catch (IOException)
        {
            // A full disk: give back the part that was written and stay a fragmented MP4.
            RandomAccess.SetLength(file, length);
            throw;
        }

        // The index must be on the disk before the header that makes the file depend on it.
        RandomAccess.FlushToDisk(file);
        RandomAccess.Write(file, MediaDataHeader(length - mediaStart), mediaStart);
        return FragmentedMp4Outcome.Converted;
    }

    private readonly record struct Box(uint Type, long Start, long Body, long End);

    private sealed class Track
    {
        public uint Id { get; init; }

        public uint DefaultDescription { get; set; } = 1;

        public uint DefaultDuration { get; set; }

        public uint DefaultSize { get; set; }

        public uint DefaultFlags { get; set; }

        public List<uint> Sizes { get; } = [];

        public List<uint> Durations { get; } = [];

        public List<int> CompositionOffsets { get; } = [];

        /// <summary>1-based numbers of the samples a player can start from.</summary>
        public List<uint> SyncSamples { get; } = [];

        public List<Chunk> Chunks { get; } = [];

        public ulong Duration { get; set; }

        /// <summary>
        /// One tick less than the frames take. Media Foundation rounds the length down in the files it
        /// writes itself; Windows Media Player keeps the last frame on the screen, whatever is sought
        /// next, once it has played a file to an end that is not before the last frame's.
        /// </summary>
        public ulong DeclaredDuration => Duration == 0 ? 0 : Duration - 1;
    }

    private readonly record struct Chunk(long Offset, uint Samples, uint Description);

    private readonly record struct Sample(uint Size, uint Duration, uint Flags, int CompositionOffset);

    private readonly record struct Run(Track Track, long Offset, uint Description, List<Sample> Samples);

    /// <summary>The complete fragments behind the movie header, each with the media that follows it.</summary>
    private static List<(Box Header, Box Media)> FindFragments(SafeFileHandle file, long position, long length)
    {
        var fragments = new List<(Box, Box)>();
        // A movie box here is the index of an earlier conversion that did not reach its last write.
        while (TryReadBox(file, position, length, out Box box) && box.Type != Movie)
        {
            position = box.End;
            if (box.Type != Fragment)
            {
                continue;
            }

            if (!TryReadBox(file, position, length, out Box media))
            {
                break; // cut off in its media
            }

            if (media.Type == MediaData)
            {
                fragments.Add((box, media));
                position = media.End;
            }
        }

        return fragments;
    }

    /// <summary>Reads one top-level box; false when it is cut off (its type is still set), or is no box at all.</summary>
    private static bool TryReadBox(SafeFileHandle file, long start, long length, out Box box)
    {
        box = default;
        Span<byte> header = stackalloc byte[16];
        int read = RandomAccess.Read(file, header, start);
        if (read < 8)
        {
            return false;
        }

        long size = BinaryPrimitives.ReadUInt32BigEndian(header);
        uint type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        box = new Box(type, start, length, length);
        int headerSize = 8;
        if (size == 1)
        {
            if (read < 16)
            {
                return false;
            }

            size = BinaryPrimitives.ReadInt64BigEndian(header[8..]);
            headerSize = 16;
        }

        // A size of zero ("to the end of the file") is what an unwritten sector looks like too.
        if (type == 0 || size < headerSize || size > length - start)
        {
            return false;
        }

        box = new Box(type, start, start + headerSize, start + size);
        return true;
    }

    private static byte[] ReadHeader(SafeFileHandle file, Box box)
    {
        long size = box.End - box.Body;
        if (size > MaximumHeaderBytes)
        {
            throw new InvalidDataException("The MP4 header is too long.");
        }

        byte[] bytes = new byte[size];
        ReadExactly(file, bytes, box.Body);
        return bytes;
    }

    private static void ReadExactly(SafeFileHandle file, Span<byte> buffer, long position)
    {
        while (buffer.Length > 0)
        {
            int read = RandomAccess.Read(file, buffer, position);
            if (read == 0)
            {
                throw new EndOfStreamException("The MP4 ended while its headers were read.");
            }

            buffer = buffer[read..];
            position += read;
        }
    }

    /// <summary>The boxes inside a header that is already in memory: type, whole range and body offset.</summary>
    private static List<(uint Type, Range Whole, Range Body)> Children(ReadOnlySpan<byte> parent, int start = 0)
    {
        var children = new List<(uint, Range, Range)>();
        while (parent.Length - start >= 8)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(parent[start..]);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(parent[(start + 4)..]);
            if (size < 8 || size > parent.Length - start)
            {
                throw new InvalidDataException("An MP4 header box has an invalid length.");
            }

            int end = start + (int)size;
            children.Add((type, start..end, (start + 8)..end));
            start = end;
        }

        return children;
    }

    private static ReadOnlySpan<byte> Child(ReadOnlySpan<byte> parent, uint type)
    {
        foreach ((uint childType, _, Range body) in Children(parent))
        {
            if (childType == type)
            {
                return parent[body];
            }
        }

        throw new InvalidDataException("A required MP4 header box is missing.");
    }

    /// <summary>The tracks of a fragmented movie header, or null when the movie is not fragmented.</summary>
    private static List<Track>? ReadTracks(ReadOnlySpan<byte> movie)
    {
        List<(uint Type, Range Whole, Range Body)> boxes = Children(movie);
        if (!boxes.Exists(box => box.Type == MovieExtends))
        {
            return null;
        }

        var tracks = new List<Track>();
        foreach ((uint type, _, Range body) in boxes)
        {
            if (type != TrackBox)
            {
                continue;
            }

            tracks.Add(new Track { Id = TrackId(movie[body]) });
        }

        foreach ((uint type, _, Range body) in boxes)
        {
            if (type != MovieExtends)
            {
                continue;
            }

            ReadOnlySpan<byte> extends = movie[body];
            foreach ((uint childType, _, Range childBody) in Children(extends))
            {
                if (childType != TrackDefaults)
                {
                    continue;
                }

                ReadOnlySpan<byte> defaults = extends[childBody];
                uint id = ReadUInt32(defaults, 4);
                if (tracks.Find(track => track.Id == id) is { } track)
                {
                    track.DefaultDescription = ReadUInt32(defaults, 8);
                    track.DefaultDuration = ReadUInt32(defaults, 12);
                    track.DefaultSize = ReadUInt32(defaults, 16);
                    track.DefaultFlags = ReadUInt32(defaults, 20);
                }
            }
        }

        return tracks;
    }

    /// <summary>
    /// Whether every sample of a fragment reached the disk. Space the disk never received reads as
    /// zeros, from some point on to the end of the file.
    /// </summary>
    private static bool HasItsMedia(SafeFileHandle file, (Box Header, Box Media) fragment, List<Track> tracks)
    {
        byte[] tail = new byte[UnwrittenRun];
        try
        {
            foreach (Run run in ReadRuns(file, fragment.Header, fragment.Media, tracks))
            {
                long offset = run.Offset;
                foreach (Sample sample in run.Samples)
                {
                    offset += sample.Size;
                    Span<byte> end = tail.AsSpan(0, (int)Math.Min(sample.Size, UnwrittenRun));
                    ReadExactly(file, end, offset - end.Length);
                    if (end.Length > 0 && !end.ContainsAnyExcept((byte)0))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static void AddFragment(List<Run> runs)
    {
        foreach ((Track track, long offset, uint description, List<Sample> samples) in runs)
        {
            if (samples.Count == 0)
            {
                continue;
            }

            track.Chunks.Add(new Chunk(offset, (uint)samples.Count, description));
            foreach (Sample sample in samples)
            {
                track.Sizes.Add(sample.Size);
                track.Durations.Add(sample.Duration);
                track.CompositionOffsets.Add(sample.CompositionOffset);
                track.Duration += sample.Duration;
                if ((sample.Flags & NonSyncSample) == 0)
                {
                    track.SyncSamples.Add((uint)track.Sizes.Count);
                }
            }
        }
    }

    /// <summary>Where the samples of one fragment are, and how long each lasts.</summary>
    private static List<Run> ReadRuns(SafeFileHandle file, Box header, Box media, List<Track> tracks)
    {
        List<Run> runs = ReadRuns(ReadHeader(file, header), header.Start, tracks);
        foreach (Run run in runs)
        {
            if (run.Offset < media.Body
                || run.Samples.Sum(static sample => (long)sample.Size) > media.End - run.Offset)
            {
                throw new InvalidDataException("An MP4 fragment refers to data outside it.");
            }
        }

        return runs;
    }

    private static List<Run> ReadRuns(ReadOnlySpan<byte> fragment, long fragmentStart, List<Track> tracks)
    {
        var runs = new List<Run>();
        long previousEnd = fragmentStart;
        bool first = true;
        foreach ((uint type, _, Range body) in Children(fragment))
        {
            if (type != TrackFragment)
            {
                continue;
            }

            ReadOnlySpan<byte> trackFragment = fragment[body];
            ReadOnlySpan<byte> header = Child(trackFragment, TrackFragmentHeader);
            uint flags = ReadUInt32(header, 0) & 0xFFFFFF;
            uint id = ReadUInt32(header, 4);
            Track track = tracks.Find(candidate => candidate.Id == id)
                ?? throw new InvalidDataException("An MP4 fragment belongs to no track.");
            int at = 8;
            // Without an offset of its own, a track's data starts at the fragment, or behind the
            // data of the track before it.
            long origin = (flags & 0x20000) != 0 || first ? fragmentStart : previousEnd;
            if ((flags & 0x1) != 0)
            {
                origin = checked((long)ReadUInt64(header, at));
                at += 8;
            }

            uint description = Optional(header, ref at, flags & 0x2, track.DefaultDescription);
            uint defaultDuration = Optional(header, ref at, flags & 0x8, track.DefaultDuration);
            uint defaultSize = Optional(header, ref at, flags & 0x10, track.DefaultSize);
            uint defaultFlags = Optional(header, ref at, flags & 0x20, track.DefaultFlags);
            first = false;

            long next = origin;
            foreach ((uint childType, _, Range childBody) in Children(trackFragment))
            {
                if (childType != TrackRun)
                {
                    continue;
                }

                ReadOnlySpan<byte> run = trackFragment[childBody];
                uint runFlags = ReadUInt32(run, 0) & 0xFFFFFF;
                uint count = ReadUInt32(run, 4);
                int cursor = 8;
                if ((runFlags & 0x1) != 0)
                {
                    next = origin + (int)Optional(run, ref cursor, 1, 0);
                }

                uint firstFlags = Optional(run, ref cursor, runFlags & 0x4, 0);
                int sampleBytes = 4 * BitOperations.PopCount(runFlags & 0xF00);
                if (count > MaximumHeaderBytes || (long)count * sampleBytes > run.Length - cursor)
                {
                    throw new InvalidDataException("An MP4 track run is truncated.");
                }

                var samples = new List<Sample>((int)count);
                long start = next;
                for (int index = 0; index < count; index++)
                {
                    uint duration = Optional(run, ref cursor, runFlags & 0x100, defaultDuration);
                    uint size = Optional(run, ref cursor, runFlags & 0x200, defaultSize);
                    uint sampleFlags = Optional(run, ref cursor, runFlags & 0x400,
                        index == 0 && (runFlags & 0x4) != 0 ? firstFlags : defaultFlags);
                    int composition = (int)Optional(run, ref cursor, runFlags & 0x800, 0);
                    samples.Add(new Sample(size, duration, sampleFlags, composition));
                    next += size;
                }

                runs.Add(new Run(track, start, description, samples));
            }

            previousEnd = next;
        }

        return runs;
    }

    private static uint Optional(ReadOnlySpan<byte> box, ref int at, uint present, uint fallback)
    {
        if (present == 0)
        {
            return fallback;
        }

        uint value = ReadUInt32(box, at);
        at += 4;
        return value;
    }

    private static byte[] MediaDataHeader(long size)
    {
        // The short form is a single eight-byte write; the long one still fits in one sector.
        byte[] header = new byte[size <= uint.MaxValue ? 8 : 16];
        BinaryPrimitives.WriteUInt32BigEndian(header, size <= uint.MaxValue ? (uint)size : 1);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), MediaData);
        if (header.Length == 16)
        {
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(8), size);
        }

        return header;
    }

    /// <summary>The recording's own movie header with its durations and sample tables filled in.</summary>
    private static byte[] BuildMovie(ReadOnlySpan<byte> movie, List<Track> tracks)
    {
        uint movieTimescale = Timescale(Child(movie, MovieHeader));
        if (movieTimescale == 0)
        {
            throw new InvalidDataException("The MP4 timescale is invalid.");
        }

        var output = new BoxWriter();
        int start = output.Begin(Movie);
        ulong longest = 0;
        var durations = new Dictionary<uint, ulong>();
        foreach ((uint type, _, Range body) in Children(movie))
        {
            if (type != TrackBox)
            {
                continue;
            }

            Track track = TrackOf(movie[body], tracks);
            uint timescale = Timescale(Child(Child(movie[body], Media), MediaHeader));
            ulong duration = timescale == 0
                ? 0
                : (ulong)((UInt128)track.DeclaredDuration * movieTimescale / timescale);
            durations[track.Id] = duration;
            longest = Math.Max(longest, duration);
        }

        foreach ((uint type, Range whole, Range body) in Children(movie))
        {
            switch (type)
            {
                case MovieExtends:
                    break;
                case MovieHeader:
                    // creation and modification time, timescale, duration, then the fixed rest
                    WriteTimedHeader(output, type, movie[body], between: 4, longest);
                    break;
                case TrackBox:
                    Track track = TrackOf(movie[body], tracks);
                    if (track.Sizes.Count > 0)
                    {
                        WriteTrack(output, movie[body], track, durations[track.Id]);
                    }

                    break;
                default:
                    output.Write(movie[whole]);
                    break;
            }
        }

        output.End(start);
        return output.ToArray();
    }

    private static uint TrackId(ReadOnlySpan<byte> trackBox)
    {
        ReadOnlySpan<byte> header = Child(trackBox, TrackHeader);
        return ReadUInt32(header, header[0] == 1 ? 20 : 12);
    }

    private static Track TrackOf(ReadOnlySpan<byte> trackBox, List<Track> tracks)
    {
        uint id = TrackId(trackBox);
        return tracks.Find(track => track.Id == id)
            ?? throw new InvalidDataException("An MP4 track has no number.");
    }

    private static void WriteTrack(BoxWriter output, ReadOnlySpan<byte> trackBox, Track track, ulong movieDuration)
    {
        int start = output.Begin(TrackBox);
        foreach ((uint type, Range whole, Range body) in Children(trackBox))
        {
            if (type == TrackHeader)
            {
                // creation and modification time, track number and a reserved word, duration
                WriteTimedHeader(output, type, trackBox[body], between: 8, movieDuration);
            }
            else if (type == Media)
            {
                WriteMedia(output, trackBox[body], track);
            }
            else
            {
                output.Write(trackBox[whole]);
            }
        }

        output.End(start);
    }

    private static void WriteMedia(BoxWriter output, ReadOnlySpan<byte> media, Track track)
    {
        int start = output.Begin(Media);
        foreach ((uint type, Range whole, Range body) in Children(media))
        {
            if (type == MediaHeader)
            {
                WriteTimedHeader(output, type, media[body], between: 4, track.DeclaredDuration);
            }
            else if (type == MediaInformation)
            {
                int information = output.Begin(MediaInformation);
                ReadOnlySpan<byte> parts = media[body];
                foreach ((uint partType, Range partWhole, Range partBody) in Children(parts))
                {
                    if (partType == SampleTable)
                    {
                        WriteSampleTable(output, parts[partBody], track);
                    }
                    else
                    {
                        output.Write(parts[partWhole]);
                    }
                }

                output.End(information);
            }
            else
            {
                output.Write(media[whole]);
            }
        }

        output.End(start);
    }

    private static void WriteSampleTable(BoxWriter output, ReadOnlySpan<byte> empty, Track track)
    {
        int start = output.Begin(SampleTable);
        foreach ((uint type, Range whole, _) in Children(empty))
        {
            if (type == SampleDescription)
            {
                output.Write(empty[whole]);
            }
        }

        WriteRuns(output, "stts"u8, 0, track.Durations, static duration => duration);
        if (track.CompositionOffsets.Exists(static offset => offset != 0))
        {
            WriteRuns(output, "ctts"u8, 1, track.CompositionOffsets, static offset => unchecked((uint)offset));
        }

        int chunks = output.Begin("stsc"u8);
        output.UInt32(0);
        int chunkCount = output.Reserve();
        uint entries = 0;
        for (int index = 0; index < track.Chunks.Count; index++)
        {
            Chunk chunk = track.Chunks[index];
            if (index > 0 && track.Chunks[index - 1].Samples == chunk.Samples
                && track.Chunks[index - 1].Description == chunk.Description)
            {
                continue;
            }

            output.UInt32((uint)index + 1);
            output.UInt32(chunk.Samples);
            output.UInt32(chunk.Description);
            entries++;
        }

        output.Fill(chunkCount, entries);
        output.End(chunks);

        int sizes = output.Begin("stsz"u8);
        output.UInt32(0);
        output.UInt32(0);
        output.UInt32((uint)track.Sizes.Count);
        foreach (uint size in track.Sizes)
        {
            output.UInt32(size);
        }

        output.End(sizes);

        bool wide = track.Chunks[^1].Offset > uint.MaxValue;
        int offsets = output.Begin(wide ? "co64"u8 : "stco"u8);
        output.UInt32(0);
        output.UInt32((uint)track.Chunks.Count);
        foreach (Chunk chunk in track.Chunks)
        {
            if (wide)
            {
                output.UInt64((ulong)chunk.Offset);
            }
            else
            {
                output.UInt32((uint)chunk.Offset);
            }
        }

        output.End(offsets);

        // Without this box every sample is one a player can start from, as audio samples are.
        if (track.SyncSamples.Count != track.Sizes.Count)
        {
            int sync = output.Begin("stss"u8);
            output.UInt32(0);
            output.UInt32((uint)track.SyncSamples.Count);
            foreach (uint sample in track.SyncSamples)
            {
                output.UInt32(sample);
            }

            output.End(sync);
        }

        output.End(start);
    }

    /// <summary>A table of (count, value) pairs for consecutive equal values.</summary>
    private static void WriteRuns<T>(
        BoxWriter output, ReadOnlySpan<byte> type, byte version, List<T> values, Func<T, uint> encode)
        where T : IEquatable<T>
    {
        int start = output.Begin(type);
        output.UInt32((uint)version << 24);
        int count = output.Reserve();
        uint entries = 0;
        for (int index = 0; index < values.Count;)
        {
            int end = index + 1;
            while (end < values.Count && values[end].Equals(values[index]))
            {
                end++;
            }

            output.UInt32((uint)(end - index));
            output.UInt32(encode(values[index]));
            entries++;
            index = end;
        }

        output.Fill(count, entries);
        output.End(start);
    }

    private static uint Timescale(ReadOnlySpan<byte> header) => ReadUInt32(header, header[0] == 1 ? 20 : 12);

    /// <summary>
    /// Copies an mvhd, tkhd or mdhd box with a new duration, in the 32-bit form ordinary MP4 files
    /// use whenever its times fit.
    /// </summary>
    /// <param name="between">Bytes between the two times and the duration.</param>
    private static void WriteTimedHeader(
        BoxWriter output, uint type, ReadOnlySpan<byte> header, int between, ulong duration)
    {
        bool wide = header[0] == 1;
        ulong created = wide ? ReadUInt64(header, 4) : ReadUInt32(header, 4);
        ulong modified = wide ? ReadUInt64(header, 12) : ReadUInt32(header, 8);
        int middle = wide ? 20 : 12;
        int rest = middle + between + (wide ? 8 : 4);
        if (rest > header.Length)
        {
            throw new InvalidDataException("An MP4 header is truncated.");
        }

        bool write64 = Math.Max(duration, Math.Max(created, modified)) > uint.MaxValue - 1;
        int start = output.Begin(type);
        output.UInt32((write64 ? 0x01000000u : 0) | (ReadUInt32(header, 0) & 0xFFFFFF));
        WriteTime(created);
        WriteTime(modified);
        output.Write(header.Slice(middle, between));
        WriteTime(duration);
        output.Write(header[rest..]);
        output.End(start);

        void WriteTime(ulong value)
        {
            if (write64)
            {
                output.UInt64(value);
            }
            else
            {
                output.UInt32((uint)value);
            }
        }
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> box, int offset) =>
        box.Length - offset >= 4
            ? BinaryPrimitives.ReadUInt32BigEndian(box[offset..])
            : throw new InvalidDataException("An MP4 header is truncated.");

    private static ulong ReadUInt64(ReadOnlySpan<byte> box, int offset) =>
        box.Length - offset >= 8
            ? BinaryPrimitives.ReadUInt64BigEndian(box[offset..])
            : throw new InvalidDataException("An MP4 header is truncated.");

    /// <summary>Builds nested boxes in memory; a box's length is filled in when it ends.</summary>
    private sealed class BoxWriter
    {
        private readonly ArrayBufferWriter<byte> _bytes = new(4096);
        private readonly List<(int At, uint Value)> _fixes = [];

        internal int Begin(uint type)
        {
            int start = _bytes.WrittenCount;
            UInt32(0);
            UInt32(type);
            return start;
        }

        internal int Begin(ReadOnlySpan<byte> type) => Begin(BinaryPrimitives.ReadUInt32BigEndian(type));

        internal void End(int start) => Fill(start, (uint)(_bytes.WrittenCount - start));

        internal int Reserve()
        {
            int at = _bytes.WrittenCount;
            UInt32(0);
            return at;
        }

        internal void Fill(int at, uint value) => _fixes.Add((at, value));

        internal void Write(ReadOnlySpan<byte> bytes) => _bytes.Write(bytes);

        internal void UInt32(uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(_bytes.GetSpan(4), value);
            _bytes.Advance(4);
        }

        internal void UInt64(ulong value)
        {
            BinaryPrimitives.WriteUInt64BigEndian(_bytes.GetSpan(8), value);
            _bytes.Advance(8);
        }

        internal byte[] ToArray()
        {
            byte[] result = _bytes.WrittenSpan.ToArray();
            foreach ((int at, uint value) in _fixes)
            {
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(at), value);
            }

            return result;
        }
    }
}
