using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Queue;
using MyCapture.Core.Serialization;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>
/// Hangul in the library index costs its own three bytes, not a six-byte escape, and an index
/// written either way reads back the same in this version and in earlier ones.
/// </summary>
public sealed class StoredTextEncodingTests
{
    private const string Recognized = "회의실 예약 확인서\r\n금액 12,000원 \"확정\" C:\\문서 <b>&</b> 😀";

    // Versions through 6.6.0 used the serializer's default encoder.
    private static readonly JsonSerializerOptions EarlierVersion =
        new(JsonDefaults.Compact) { Encoder = JavaScriptEncoder.Default };

    [Fact]
    public async Task Hangul_IsStoredAsItself_InTheIndexAndTheCaptureMetadata()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue queue = NewQueue(workspace);
        CaptureRecord record = AddRecord(queue);
        using (CaptureWriteReservation reservation = await queue.ReservePublicationAsync())
            await queue.PublishRecordAsync(record, reservation);

        foreach (string path in new[] { workspace.Paths.IndexFile, queue.GetFilePath(record, CaptureFileNames.Meta) })
        {
            string text = File.ReadAllText(path);
            Assert.Contains("회의실 예약 확인서", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\\uD68C", text, StringComparison.OrdinalIgnoreCase); // 회
        }
        Assert.True(new FileInfo(workspace.Paths.IndexFile).Length
            < JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 2, records = queue.Records }, EarlierVersion).Length);
    }

    [Fact]
    public void AnIndexWithEscapedHangul_LoadsTheSameText_AndEarlierVersionsReadTheNewFile()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue source = NewQueue(workspace);
        CaptureRecord record = AddRecord(source);
        workspace.Paths.EnsureCreated();
        string escaped = JsonSerializer.Serialize(new { schemaVersion = 2, records = source.Records }, EarlierVersion);
        Assert.Contains("\\uD68C", escaped, StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(workspace.Paths.IndexFile, escaped, new UTF8Encoding(false));

        CaptureQueue loaded = NewQueue(workspace);
        loaded.Load();
        Assert.Equal(Recognized, Assert.Single(loaded.Records).OcrText);
        loaded.Save();

        var reread = JsonSerializer.Deserialize<CaptureIndexFile>(File.ReadAllBytes(workspace.Paths.IndexFile), EarlierVersion);
        CaptureRecord earlier = Assert.Single(reread!.Records);
        Assert.Equal(record.Id, earlier.Id);
        Assert.Equal(Recognized, earlier.OcrText);
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\\")]
    [InlineData("<")]
    [InlineData(">")]
    [InlineData("&")]
    [InlineData("'")]
    [InlineData("\u0001")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void CharactersThatEndOrBreakAString_StayEscaped(string character)
    {
        string json = JsonSerializer.Serialize("가" + character + "나", JsonDefaults.Compact);

        Assert.StartsWith("\"가\\", json, StringComparison.Ordinal);
        Assert.EndsWith("나\"", json, StringComparison.Ordinal);
        Assert.Equal("가" + character + "나", JsonSerializer.Deserialize<string>(json, EarlierVersion));
    }

    private static CaptureQueue NewQueue(TempWorkspace workspace) =>
        new(workspace.Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);

    private static CaptureRecord AddRecord(CaptureQueue queue)
    {
        var record = new CaptureRecord { Width = 2, Height = 2, OcrText = Recognized, Title = "예약" };
        queue.Add(record);
        Directory.CreateDirectory(queue.GetDirectory(record));
        File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Original), [0]);
        return record;
    }
}
