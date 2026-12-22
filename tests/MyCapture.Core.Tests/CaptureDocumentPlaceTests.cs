using System.Text.Json;
using System.Text.Json.Nodes;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Core.Queue;
using MyCapture.Core.Serialization;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class CaptureDocumentPlaceTests
{
    private const string Workbook = @"C:\Work\단가표.xlsx", Excel = @"C:\Office\EXCEL.EXE";

    [Theory]
    [InlineData("단가표", "B4:H30", "단가표!B4:H30", "단가표 B4:H30")]
    [InlineData("Sheet1", "A1", "Sheet1!A1", "Sheet1 A1")]
    [InlineData("Q4 'final'!", "XFD1048576", "Q4 'final'!!XFD1048576", "Q4 'final'! XFD1048576")]
    public void ASheetAndItsCellsAreKeptAsOneReference(string sheet, string cells, string stored, string shown)
    {
        Assert.Equal(stored, CaptureDocumentPlace.Create(sheet, cells));
        Assert.True(CaptureDocumentPlace.TryRead(stored, out string readSheet, out string readCells));
        Assert.Equal((sheet, cells), (readSheet, readCells));
        Assert.Equal(shown, CaptureDocumentPlace.DisplayText(stored));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("B4:H30")]
    [InlineData("!B4:H30")]
    [InlineData(" !B4")]
    [InlineData("Sheet1!")]
    [InlineData("Sheet1!b4")]
    [InlineData("Sheet1!$B$4")]
    [InlineData("Sheet1!A0")]
    [InlineData("Sheet1!A1:B2:C3")]
    [InlineData("Sheet1!A1,C3")]
    [InlineData("Sheet1!A1\n")]
    [InlineData("Sheet1!Total")]
    [InlineData("[Other.xlsx]Sheet1!A1")]
    [InlineData("C:\\Work\\Sheet1!A1")]
    [InlineData("Two\nlines!A1")]
    [InlineData("A sheet name longer than Excel's 31!A1")]
    public void AnythingExcelCouldNotHaveReportedIsDropped(string? value)
    {
        Assert.False(CaptureDocumentPlace.TryRead(value, out _, out _));
        Assert.Empty(CaptureDocumentPlace.Normalize(value));
        Assert.Empty(CaptureDocumentPlace.DisplayText(value));
    }

    [Fact]
    public void ThePlaceIsNamedAfterTheDocumentAndChangesNeitherTheTargetNorTheSearch()
    {
        CaptureProvenance plain = CaptureProvenance.Create(documentPath: Workbook, appName: "Excel");
        CaptureProvenance source = CaptureProvenance.Create(documentPath: Workbook, appName: "Excel", documentPlace: "2분기!B4:H30");
        Assert.Equal("단가표.xlsx · 2분기 B4:H30", source.DisplayText);
        Assert.Equal(source.DisplayText, source.BadgeText);
        Assert.Equal(string.Join(Environment.NewLine, Workbook, "2분기 B4:H30", "Excel"), source.Tooltip);
        Assert.Equal((plain.DocumentPath, plain.SearchQuery, plain.Kind), (source.DocumentPath, source.SearchQuery, source.Kind));
        Assert.NotEqual(plain, source);
        Assert.Empty(CaptureProvenance.Create(appName: "Excel", documentPlace: "2분기!B4:H30").DocumentPlace);
        Assert.Equal("단가표.xlsx", CaptureProvenance.Create(documentPath: Workbook, documentPlace: "2분기!Total").DisplayText);
    }

    [Fact]
    public void ARecordKeepsThePlaceWithItsDocumentAndOlderBuildsLoseOnlyThePlace()
    {
        var record = new CaptureRecord { Width = 10, Height = 10 };
        record.SetSourceDetails(CaptureSourceDetails.Create("Excel", Excel, Workbook, null, CaptureDocumentOrigin.Window, "2분기!B4:H30"));
        foreach (JsonSerializerOptions options in new[] { JsonDefaults.Compact, JsonDefaults.Readable })
        {
            CaptureRecord loaded = JsonSerializer.Deserialize<CaptureRecord>(JsonSerializer.Serialize(record, options), options)!;
            Assert.Equal("2분기!B4:H30", loaded.SourceDocumentPlace);
            Assert.Equal(record.SourceDetails, loaded.SourceDetails);
            Assert.Equal("단가표.xlsx · 2분기 B4:H30", CaptureProvenance.FromRecord(loaded).DisplayText);
        }

        // What 6.6.0 writes back after reading this record: everything but the one field it does not know.
        JsonObject older = JsonNode.Parse(JsonSerializer.Serialize(record, JsonDefaults.Compact))!.AsObject();
        Assert.True(older.Remove("sourceDocumentPlace"));
        CaptureRecord back = JsonSerializer.Deserialize<CaptureRecord>(older.ToJsonString(), JsonDefaults.Compact)!;
        Assert.Equal(Workbook, back.SourceDetails.DocumentPath);
        Assert.Empty(back.SourceDetails.DocumentPlace);

        // Without a place, or once the source is cleared, the record keeps its old shape.
        record.SetSourceDetails(CaptureSourceDetails.Create("Excel", Excel, Workbook));
        Assert.DoesNotContain("sourceDocumentPlace", JsonSerializer.Serialize(record, JsonDefaults.Compact));
        record.SourceDocumentPlace = "not a place";
        Assert.Empty(record.SourceDetails.DocumentPlace);
        record.SetSourceDetails(null);
        Assert.Null(record.SourceDocumentPlace);
        Assert.Empty(CaptureSourceDetails.Create("Excel", Excel, null, documentPlace: "2분기!B4:H30").DocumentPlace);
    }

    [Fact]
    public void ASavedPinKeepsThePlaceAndAnOlderSessionLoadsWithoutOne()
    {
        var pin = new PinSessionPin(Guid.NewGuid(), PinSessionContentKind.Image, null, "", false, 160, 90, 1, 1, null,
            SourceDocumentPath: Workbook, SourceDocumentPlace: "2분기!B4:H30");
        string json = JsonSerializer.Serialize(pin, JsonDefaults.Compact);
        Assert.Equal(pin, JsonSerializer.Deserialize<PinSessionPin>(json, JsonDefaults.Compact));
        JsonObject older = JsonNode.Parse(json)!.AsObject();
        Assert.True(older.Remove("sourceDocumentPlace"));
        Assert.Equal(pin with { SourceDocumentPlace = null },
            JsonSerializer.Deserialize<PinSessionPin>(older.ToJsonString(), JsonDefaults.Compact));
    }
}
