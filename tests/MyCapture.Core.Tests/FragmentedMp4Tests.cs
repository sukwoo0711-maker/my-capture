using System.Buffers.Binary;
using System.Text;
using MyCapture.Core.Recording;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>
/// A recording is written in fragments so that a crash loses only the last one, and gets the single
/// index ordinary MP4 files have when it stops or when the next start finds it cut off.
/// </summary>
public sealed class FragmentedMp4Tests : IDisposable
{
    private const uint Sync = 0;
    private const uint NonSync = 0x00010000;
    private const int MediaStart = 63;

    private readonly string _root = TestRecycleBin.CreateTempSubdirectory("mc-fragmented-mp4-").FullName;

    public void Dispose() => TestRecycleBin.DeleteDirectory(_root, recursive: true);

    [Fact]
    public void FragmentsGetOneIndexAndTheirFramesStayWhereTheyAre()
    {
        var clip = new Clip(tracks: 1);
        clip.AddFragment(new Frames(1, [40, 9, 7], [1000, 1000, 1000], [Sync, NonSync, NonSync]));
        clip.AddFragment(new Frames(1, [8, 41, 6], [1000, 1500, 1000], [NonSync, Sync, NonSync]));
        clip.AddFragment(new Frames(1, [5], [1000], [NonSync]));
        byte[] before = clip.ToArray();
        string path = Write(before);

        Assert.Equal(FragmentedMp4Outcome.Converted, FragmentedMp4.MakeOrdinary(path));

        byte[] after = File.ReadAllBytes(path);
        List<Box> boxes = Boxes(after, 0, after.Length);
        Assert.Equal(["ftyp", "uuid", "mdat", "moov"], boxes.Select(box => box.Type));
        // Only the header in front of the fragments changed; the index is behind them.
        Assert.Equal(MediaStart, boxes[2].Start);
        Assert.Equal(before.Length, boxes[2].End);
        Assert.Equal(before.AsSpan(0, MediaStart), after.AsSpan(0, MediaStart));
        Assert.Equal(before.AsSpan(MediaStart + 8), after.AsSpan(MediaStart + 8, before.Length - MediaStart - 8));

        Table table = ReadTable(after, track: 0);
        Assert.Equal(clip.Written(1), table.Samples(after));
        Assert.Equal([1000, 1000, 1000, 1000, 1500, 1000, 1000], table.Durations);
        Assert.Equal([1, 5], table.SyncSamples);
        // One tick before the last frame ends, as Media Foundation rounds the length of its own files.
        Assert.Equal(7499u, table.MediaDuration);
        Assert.Equal(7499u, table.TrackDuration);
        Assert.Equal(7499u, table.MovieDuration);
        Assert.DoesNotContain("ctts", table.Boxes);
        Assert.DoesNotContain("mvex", Boxes(after, boxes[3].Start + 8, boxes[3].End).Select(box => box.Type));
        // The duration the editor reads is there again; a fragmented file declares none.
        using var original = new MemoryStream(before);
        using var converted = new MemoryStream(after);
        Assert.Null(Mp4VideoTrackDuration.ReadMilliseconds(original));
        Assert.Equal(7499 / 30.0, Mp4VideoTrackDuration.ReadMilliseconds(converted)!.Value, 6);
    }

    [Fact]
    public void AnInterruptedConversionRunsAgainAndAFinishedOneIsLeftAlone()
    {
        var clip = new Clip(tracks: 1);
        clip.AddFragment(new Frames(1, [40, 9], [1000, 1000], [Sync, NonSync]));
        clip.AddFragment(new Frames(1, [8], [1000], [NonSync]));
        byte[] before = clip.ToArray();
        string path = Write(before);
        Assert.Equal(FragmentedMp4Outcome.Converted, FragmentedMp4.MakeOrdinary(path));
        byte[] finished = File.ReadAllBytes(path);

        Assert.Equal(FragmentedMp4Outcome.Ordinary, FragmentedMp4.MakeOrdinary(path, interrupted: true));
        Assert.Equal(finished, File.ReadAllBytes(path));

        // The index was appended, but the process ended before the header in front was changed.
        byte[] halfway = [.. before, .. finished.AsSpan(before.Length)];
        File.WriteAllBytes(path, halfway);
        Assert.Equal(FragmentedMp4Outcome.Converted, FragmentedMp4.MakeOrdinary(path, interrupted: true));
        byte[] again = File.ReadAllBytes(path);
        Assert.Equal(["ftyp", "uuid", "mdat", "moov"], Boxes(again, 0, again.Length).Select(box => box.Type));
        Assert.Equal(clip.Written(1), ReadTable(again, track: 0).Samples(again));
    }

    [Theory]
    [InlineData(3)] // inside the last fragment's own header
    [InlineData(120)] // inside the header of its media
    [InlineData(150)] // inside its media
    public void AFragmentThatWasCutOffIsLeftOut(int kept)
    {
        var clip = new Clip(tracks: 1);
        clip.AddFragment(new Frames(1, [40, 9], [1000, 1000], [Sync, NonSync]));
        int complete = clip.Length;
        clip.AddFragment(new Frames(1, [60, 60], [1000, 1000], [NonSync, NonSync]));
        Assert.True(complete + kept < clip.Length);
        string path = Write(clip.ToArray().AsSpan(0, complete + kept).ToArray());

        Assert.Equal(FragmentedMp4Outcome.Converted, FragmentedMp4.MakeOrdinary(path, interrupted: true));

        byte[] after = File.ReadAllBytes(path);
        Table table = ReadTable(after, track: 0);
        Assert.Equal(clip.Written(1)[..2], table.Samples(after));
        Assert.Equal(1999u, table.MovieDuration);
    }

    [Theory]
    [InlineData(200)] // the end of the last fragment's media
    [InlineData(400)] // reaches into the media of the fragment before it
    [InlineData(560)] // and into that fragment's header
    public void TheEndAPowerFailureKeptFromTheDiskIsLeftOut(int unwritten)
    {
        var clip = new Clip(tracks: 1);
        for (int fragment = 0; fragment < 4; fragment++)
        {
            clip.AddFragment(new Frames(1, [100, 100], [1000, 1000], [fragment == 0 ? Sync : NonSync, NonSync]));
        }

        byte[] bytes = clip.ToArray();
        int fragmentLength = clip.LastFragmentLength;
        // The file has its full length, but the disk never received its end.
        bytes.AsSpan(bytes.Length - unwritten).Clear();
        string path = Write(bytes);
        int lost = (unwritten + fragmentLength - 1) / fragmentLength;

        Assert.Equal(FragmentedMp4Outcome.Converted, FragmentedMp4.MakeOrdinary(path, interrupted: true));

        byte[] after = File.ReadAllBytes(path);
        Assert.Equal(clip.Written(1)[..(8 - (lost * 2))], ReadTable(after, track: 0).Samples(after));
    }

    [Fact]
    public void EveryTrackAndLateFrameKeepsItsPlace()
    {
        var clip = new Clip(tracks: 2);
        clip.AddFragment(
            new Frames(1, [40, 9, 12], [500, 500, 500], [Sync, NonSync, NonSync]) { Offsets = [0, 500, -500] },
            new Frames(2, [21, 22], [1024, 1024], [Sync, Sync]));
        clip.AddFragment(
            new Frames(1, [8], [500], [NonSync]),
            new Frames(2, [23, 24, 25], [1024, 1024, 1024], [Sync, Sync, Sync]));
        string path = Write(clip.ToArray());

        Assert.Equal(FragmentedMp4Outcome.Converted, FragmentedMp4.MakeOrdinary(path));

        byte[] after = File.ReadAllBytes(path);
        Table video = ReadTable(after, track: 0);
        Table audio = ReadTable(after, track: 1);
        Assert.Equal(clip.Written(1), video.Samples(after));
        Assert.Equal(clip.Written(2), audio.Samples(after));
        Assert.Equal([0, 500, -500, 0], video.CompositionOffsets);
        Assert.Equal([1], video.SyncSamples);
        // Without the box a player can start from every sample, as in ordinary audio.
        Assert.DoesNotContain("stss", audio.Boxes);
        Assert.Equal(5119u, audio.MediaDuration);
        Assert.Equal(5119u, audio.MovieDuration);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public void ARecordingWithoutItsIndexIsReportedAndNotChanged(int missing)
    {
        // What a version that indexed a recording only at the end leaves after a crash.
        byte[] complete = [.. Prefix(), .. Bytes("mdat", new byte[5000])];
        byte[] bytes = complete.AsSpan(0, complete.Length - missing).ToArray();
        string path = Write(bytes);

        Assert.Equal(FragmentedMp4Outcome.Unfinished, FragmentedMp4.MakeOrdinary(path, interrupted: true));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(24)]
    [InlineData(MediaStart)]
    [InlineData(int.MaxValue)]
    public void ARecordingThatStoppedBeforeItsFirstFragmentIsEmpty(int length)
    {
        byte[] bytes = new Clip(tracks: 1).ToArray();
        bytes = bytes.AsSpan(0, Math.Min(length, bytes.Length)).ToArray();
        string path = Write(bytes);

        Assert.Equal(FragmentedMp4Outcome.Empty, FragmentedMp4.MakeOrdinary(path, interrupted: true));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOrdinaryFileIsLeftAlone(bool indexFirst)
    {
        byte[] index = Bytes("moov", Bytes("mvhd", new byte[100]));
        byte[] media = Bytes("mdat", [1, 2, 3]);
        byte[] bytes = indexFirst ? [.. Prefix(), .. index, .. media] : [.. Prefix(), .. media, .. index];
        string path = Write(bytes);

        Assert.Equal(FragmentedMp4Outcome.Ordinary, FragmentedMp4.MakeOrdinary(path, interrupted: true));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void AFragmentThatPointsOutsideItsMediaLeavesTheFileUnchanged()
    {
        var clip = new Clip(tracks: 1);
        clip.AddFragment(new Frames(1, [40], [1000], [Sync]) { DeclaredExtra = 1 });
        clip.AddFragment(new Frames(1, [8], [1000], [NonSync]));
        byte[] bytes = clip.ToArray();
        string path = Write(bytes);

        Assert.Throws<InvalidDataException>(() => FragmentedMp4.MakeOrdinary(path, interrupted: true));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    private string Write(byte[] bytes)
    {
        string path = Path.Combine(_root, "recording.mp4");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Prefix() => [.. Bytes("ftyp", Encoding.ASCII.GetBytes("mp42\0\0\0\0mp41isom")), .. Bytes("uuid", new byte[31])];

    /// <summary>The frames of one track in one fragment.</summary>
    private sealed record Frames(uint Track, int[] Sizes, uint[] Durations, uint[] Flags)
    {
        internal int[]? Offsets { get; init; }

        /// <summary>Makes the last frame claim more bytes than the fragment holds.</summary>
        internal int DeclaredExtra { get; init; }
    }

    /// <summary>A recording as the encoder writes it: an index without samples, then fragments.</summary>
    private sealed class Clip
    {
        private readonly MemoryStream _file = new();
        private readonly Dictionary<uint, List<byte[]>> _written = [];
        private readonly bool _several;
        private byte _next = 1;

        internal Clip(int tracks)
        {
            _several = tracks > 1;
            byte[] movieHeader = new byte[112]; // version 1, as Media Foundation writes it
            movieHeader[0] = 1;
            BinaryPrimitives.WriteUInt32BigEndian(movieHeader.AsSpan(20), 30_000);
            var movie = new List<byte>(Bytes("mvhd", movieHeader));
            var defaults = new List<byte>();
            for (uint track = 1; track <= tracks; track++)
            {
                movie.AddRange(Track(track));
                byte[] trackDefaults = new byte[24];
                BinaryPrimitives.WriteUInt32BigEndian(trackDefaults.AsSpan(4), track);
                BinaryPrimitives.WriteUInt32BigEndian(trackDefaults.AsSpan(8), 1);
                BinaryPrimitives.WriteUInt32BigEndian(trackDefaults.AsSpan(12), 1024);
                defaults.AddRange(Bytes("trex", trackDefaults));
                _written[track] = [];
            }

            movie.AddRange(Bytes("mvex", [.. defaults]));
            _file.Write([.. Prefix(), .. Bytes("pdin", new byte[12]), .. Bytes("moov", [.. movie])]);
        }

        internal int Length => (int)_file.Length;

        internal int LastFragmentLength { get; private set; }

        internal byte[] ToArray() => _file.ToArray();

        internal byte[][] Written(uint track) => [.. _written[track]];

        internal void AddFragment(params Frames[] tracks)
        {
            long start = _file.Length;
            // The header's length does not depend on the offsets in it.
            int headerLength = Header(tracks, start, 0).Length;
            _file.Write(Header(tracks, start, headerLength + 8));
            byte[][] frames = [.. tracks.SelectMany(frame => frame.Sizes.Select(size => Next(frame.Track, size)))];
            _file.Write(Bytes("mdat", [.. frames.SelectMany(frame => frame)]));
            LastFragmentLength = (int)(_file.Length - start);
        }

        private byte[] Next(uint track, int size)
        {
            byte[] frame = new byte[size];
            Array.Fill(frame, _next++);
            _written[track].Add(frame);
            return frame;
        }

        /// <summary>One track names its data by position, as the encoder does; several by distance.</summary>
        private byte[] Header(Frames[] tracks, long start, int mediaOffset)
        {
            var body = new List<byte>(Bytes("mfhd", new byte[8]));
            int offset = mediaOffset;
            foreach (Frames frames in tracks)
            {
                var header = new List<byte>(Words(_several ? 0x020000u : 0x000001u, frames.Track));
                if (!_several)
                {
                    header.AddRange(Words(0, (uint)(start + mediaOffset)));
                }

                // Only video changes from frame to frame; the other track relies on its defaults.
                uint flags = frames.Track == 1 ? 0xF01u : 0x201u;
                var run = new List<byte>(Words(flags, (uint)frames.Sizes.Length, _several ? (uint)offset : 0));
                for (int index = 0; index < frames.Sizes.Length; index++)
                {
                    int declared = frames.Sizes[index] + (index == frames.Sizes.Length - 1 ? frames.DeclaredExtra : 0);
                    run.AddRange(frames.Track == 1
                        ? Words(frames.Durations[index], (uint)declared, frames.Flags[index], unchecked((uint)(frames.Offsets?[index] ?? 0)))
                        : Words((uint)declared));
                    offset += frames.Sizes[index];
                }

                body.AddRange(Bytes("traf", [.. Bytes("tfhd", [.. header]), .. Bytes("trun", [.. run])]));
            }

            return Bytes("moof", [.. body]);
        }

        private static byte[] Track(uint id)
        {
            byte[] trackHeader = new byte[84];
            BinaryPrimitives.WriteUInt32BigEndian(trackHeader.AsSpan(12), id);
            byte[] mediaHeader = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(mediaHeader.AsSpan(12), 30_000);
            byte[] handler = new byte[25];
            Encoding.ASCII.GetBytes(id == 1 ? "vide" : "soun").CopyTo(handler, 8);
            byte[] table = Bytes("stbl",
            [
                .. Bytes("stsd", [0, 0, 0, 0, 0, 0, 0, 1, .. Bytes("avc1", [9, 9, 9])]),
                .. Bytes("stts", new byte[8]), .. Bytes("stsc", new byte[8]), .. Bytes("stsz", new byte[12]),
                .. Bytes("stco", new byte[8]), .. Bytes("stss", new byte[8]),
            ]);
            return Bytes("trak",
            [
                .. Bytes("tkhd", trackHeader),
                .. Bytes("mdia",
                [
                    .. Bytes("mdhd", mediaHeader), .. Bytes("hdlr", handler),
                    .. Bytes("minf", [.. Bytes("vmhd", new byte[12]), .. table]),
                ]),
            ]);
        }
    }

    private sealed record Box(string Type, int Start, int End);

    private sealed record Table(
        List<string> Boxes, uint[] Sizes, uint[] Offsets, (uint First, uint Samples)[] Chunks, int[] Durations,
        int[] CompositionOffsets, int[] SyncSamples, uint MediaDuration, uint TrackDuration, uint MovieDuration)
    {
        /// <summary>The bytes a player reads for each sample.</summary>
        internal byte[][] Samples(byte[] file)
        {
            var samples = new List<byte[]>();
            int sample = 0;
            for (int chunk = 0; chunk < Offsets.Length; chunk++)
            {
                uint count = Chunks.Last(entry => entry.First <= chunk + 1).Samples;
                int offset = (int)Offsets[chunk];
                for (uint index = 0; index < count; index++)
                {
                    int size = (int)Sizes[sample++];
                    samples.Add(file.AsSpan(offset, size).ToArray());
                    offset += size;
                }
            }

            Assert.Equal(Sizes.Length, sample);
            return [.. samples];
        }
    }

    private static Table ReadTable(byte[] file, int track)
    {
        Box movie = Boxes(file, 0, file.Length).Single(box => box.Type == "moov");
        List<Box> parts = Boxes(file, movie.Start + 8, movie.End);
        Box trackBox = parts.Where(box => box.Type == "trak").ElementAt(track);
        List<Box> trackParts = Boxes(file, trackBox.Start + 8, trackBox.End);
        Box media = trackParts.Single(box => box.Type == "mdia");
        List<Box> mediaParts = Boxes(file, media.Start + 8, media.End);
        Box information = mediaParts.Single(box => box.Type == "minf");
        Box table = Boxes(file, information.Start + 8, information.End).Single(box => box.Type == "stbl");
        List<Box> tables = Boxes(file, table.Start + 8, table.End);
        // The description of the pictures is the encoder's own.
        Assert.Equal(Bytes("avc1", [9, 9, 9]), file.AsSpan(tables.Single(box => box.Type == "stsd").Start + 16, 11).ToArray());

        uint[] Words(string type, int skip) => tables.Find(box => box.Type == type) is { } box
            ? [.. Enumerable.Range(0, (box.End - box.Start - 8 - skip) / 4)
                .Select(index => BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(box.Start + 8 + skip + (index * 4))))]
            : [];
        int[] Expand(string type) => [.. Words(type, 8).Chunk(2).SelectMany(pair => Enumerable.Repeat((int)pair[1], (int)pair[0]))];
        // All three are written in the short form, as ordinary recordings have them.
        uint Duration(List<Box> from, string type, int offset)
        {
            Box box = from.Single(candidate => candidate.Type == type);
            Assert.Equal(0, file[box.Start + 8]);
            return BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(box.Start + 8 + offset));
        }

        return new Table(
            [.. tables.Select(box => box.Type)],
            Words("stsz", 12),
            Words("stco", 8),
            [.. Words("stsc", 8).Chunk(3).Select(entry => (entry[0], entry[1]))],
            Expand("stts"),
            Expand("ctts"),
            [.. Words("stss", 8).Select(sample => (int)sample)],
            Duration(mediaParts, "mdhd", 16),
            Duration(trackParts, "tkhd", 20),
            Duration(parts, "mvhd", 16));
    }

    private static List<Box> Boxes(byte[] file, int start, int end)
    {
        var boxes = new List<Box>();
        while (start < end)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(start));
            Assert.InRange(size, 8, end - start);
            boxes.Add(new Box(Encoding.ASCII.GetString(file, start + 4, 4), start, start + size));
            start += size;
        }

        return boxes;
    }

    private static byte[] Words(params uint[] values)
    {
        byte[] bytes = new byte[values.Length * 4];
        for (int index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(index * 4), values[index]);
        }

        return bytes;
    }

    private static byte[] Bytes(string type, byte[] payload) =>
        [.. Words((uint)payload.Length + 8), .. Encoding.ASCII.GetBytes(type), .. payload];
}
