using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Pin;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>The look of a pin in the saved session: this version reads it back, and none of it can cost a pin.</summary>
public sealed class PinSessionLookTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    [Fact]
    public void TheLookOfAPinReadsBack()
    {
        using var workspace = new TempWorkspace();
        PinSessionSnapshot formatted = Formatted(), table = Table();
        Assert.True(Store(workspace).SaveDetailed([formatted, table]).IsComplete);

        IReadOnlyList<PinSessionSnapshot> loaded = Store(workspace).Load();
        Assert.Equal(PinTextStyle.PlainText, loaded[0].Pin.TextStyle);
        Assert.Equal(PinHtmlSamples.Describe(formatted.Pin.RichDocument!), PinHtmlSamples.Describe(loaded[0].Pin.RichDocument!));
        Assert.Equal(table.Pin.TableLook!.Cells, loaded[1].Pin.TableLook!.Cells);
        Assert.Equal([1, 1], loaded.Select(static item => item.Pin.TextLayout));
        Assert.Equal([formatted.Pin.OriginalText, table.Pin.OriginalText], loaded.Select(static item => item.Pin.OriginalText));
    }

    /// <summary>A formatted pin is never made in a look that the session would not give back.</summary>
    [Theory]
    [InlineData("<ol><li>전원 차단</li><li>밸브 잠금</li></ol>", "1.\t전원 차단\r\n2.\t밸브 잠금")]
    [InlineData("<ol type=a><li>전원 차단</li><li>밸브 잠금</li></ol>", "a. 전원 차단\n  b. 밸브 잠금")]
    [InlineData("<ol style=\"list-style-type:'1) '\"><li>전원 차단</li><li>밸브 잠금</li></ol>", "전원 차단\n밸브 잠금")]
    [InlineData("<p style='mso-list:l0 level1 lfo1'><span style='mso-list:Ignore'>가.&nbsp;</span>전원 차단</p><p style='mso-list:l0 level1 lfo1'><span style='mso-list:Ignore'>나.&nbsp;</span>밸브 잠금</p>", "가.\t전원 차단\r\n나.\t밸브 잠금")]
    [InlineData("<p style='mso-list:l1 level1 lfo2'><span style='mso-list:Ignore'>제 1 조&nbsp;</span>전원 차단</p><p style='mso-list:l1 level1 lfo2'><span style='mso-list:Ignore'>제 2 조&nbsp;</span>밸브 잠금</p>", "제 1 조\t전원 차단\r\n제 2 조\t밸브 잠금")]
    public void AListInACellAndOutsideItReadBack(string list, string text)
    {
        using var workspace = new TempWorkspace();
        text = "점검 순서\r\n" + text + "\r\n담당\t" + text + "\r\n";
        PinRichDocument document = PinHtmlReader.Read(PinHtmlSamples.Clipboard("<p><b>점검 순서</b></p>" + list + "<table><tr><td>담당</td><td>" + list + "</td></tr></table>"), text, PinHtmlSamples.IsInstalled)!;
        Assert.NotNull(document);
        PinSessionSnapshot pin = new(new PinSessionPin(Guid.NewGuid(), PinSessionContentKind.Text, text, "", true, 640, 380, 1, 1, null,
            TextStyle: PinTextStyle.PlainText, RichDocument: document, TextLayout: 1), Png);
        Assert.True(Store(workspace).SaveDetailed([pin]).IsComplete);
        PinSessionPin loaded = Assert.Single(Store(workspace).Load()).Pin;
        Assert.Equal(PinHtmlSamples.Json(document), PinHtmlSamples.Json(loaded.RichDocument));
        Assert.Equal(1, loaded.TextLayout);
    }

    /// <summary>7.0.0 skips a record it cannot read, so the kinds and styles it knows are all a pin may name.</summary>
    [Fact]
    public void AnEarlierVersionReadsTheSamePinsAsPlainTextAndGrid()
    {
        using var workspace = new TempWorkspace();
        Assert.True(Store(workspace).Save([Formatted(), Table()]));
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            IgnoreReadOnlyProperties = true,
            Converters = { new JsonStringEnumConverter<EarlierKind>(), new JsonStringEnumConverter<EarlierStyle>() },
        };
        List<EarlierPin> pins = JsonSerializer.Deserialize<EarlierSession>(ReadManifest(workspace), options)!.Pins;
        Assert.Equal([EarlierStyle.PlainText, EarlierStyle.Grid], pins.Select(static pin => pin.TextStyle));
        Assert.Equal([EarlierKind.Text, EarlierKind.Table], pins.Select(static pin => pin.Kind));
        Assert.Equal([PinHtmlSamples.WebArticle.Text, PinHtmlSamples.WebTable.Text], pins.Select(static pin => pin.OriginalText));
    }

    [Fact]
    public void APinOfAnEarlierVersionHasNoLookAndNoLayout()
    {
        using var workspace = new TempWorkspace();
        Assert.True(Store(workspace).Save([Formatted()]));
        JsonNode manifest = JsonNode.Parse(ReadManifest(workspace))!;
        JsonObject record = manifest["pins"]![0]!.AsObject();
        foreach (string property in new[] { "richDocument", "tableLook", "textLayout" }) Assert.True(record.Remove(property));
        WriteManifest(workspace, manifest);

        PinSessionPin pin = Assert.Single(Store(workspace).Load()).Pin;
        Assert.Equal(PinHtmlSamples.WebArticle.Text, pin.OriginalText);
        Assert.Null(pin.RichDocument);
        Assert.Null(pin.TableLook);
        Assert.Null(pin.TextLayout);
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("of-other-text")]
    [InlineData("of-another-kind")]
    [InlineData("not-an-object")]
    public void APinWithAnUnusableLookOpensWithoutIt(string corruption)
    {
        using var workspace = new TempWorkspace();
        PinSessionSnapshot formatted = Formatted(), table = Table();
        Assert.True(Store(workspace).Save([formatted, table]));
        JsonNode manifest = JsonNode.Parse(ReadManifest(workspace))!;
        JsonNode text = manifest["pins"]![0]!, grid = manifest["pins"]![1]!;
        switch (corruption)
        {
            case "damaged":
                text["richDocument"]!["background"] = "white";
                grid["tableLook"]!["cells"]![0]!["row"] = 1_000;
                break;
            case "of-other-text":
                text["richDocument"]!["blocks"]![0]!["runs"]![0]!["text"] = "다른 글";
                grid["tableLook"]!["foreground"] = "#000000";
                break;
            case "of-another-kind":
                text["tableLook"] = grid["tableLook"]!.DeepClone();
                grid["richDocument"] = text["richDocument"]!.DeepClone();
                break;
            default:
                text["richDocument"] = "글";
                grid["tableLook"] = new JsonArray(1, 2);
                break;
        }
        WriteManifest(workspace, manifest);

        PinSessionLoadResult loaded = Store(workspace).LoadDetailed();
        Assert.False(loaded.ManifestUnreadable);
        Assert.Equal([formatted.Pin.Id, table.Pin.Id], loaded.Pins.Select(static item => item.Pin.Id));
        Assert.All(loaded.Pins, static item => Assert.Null(item.Pin.RichDocument));
        Assert.All(loaded.Pins, static item => Assert.Null(item.Pin.TableLook));
        // The saved picture shows the look that is gone, so the pin is drawn again.
        Assert.All(loaded.Pins, static item => Assert.Null(item.Pin.TextLayout));
        Assert.All(loaded.Pins, static item => Assert.Equal(Png, item.PngBytes));
    }

    private static PinSessionSnapshot Formatted()
    {
        PinHtmlSample sample = PinHtmlSamples.WebArticle;
        return new(new PinSessionPin(Guid.NewGuid(), PinSessionContentKind.Text, sample.Text, "", true, 640, 380, 1, 1, null,
            TextStyle: PinTextStyle.PlainText, RichDocument: PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled), TextLayout: 1), Png);
    }

    private static PinSessionSnapshot Table()
    {
        PinHtmlSample sample = PinHtmlSamples.WebTable;
        IReadOnlyList<IReadOnlyList<string>> rows = sample.Text.Split("\r\n").Select(static line => (IReadOnlyList<string>)line.Split('\t')).ToArray();
        return new(new PinSessionPin(Guid.NewGuid(), PinSessionContentKind.Table, sample.Text, "", true, 256, 168, 1, 1, null,
            TextStyle: PinTextStyle.Grid, TableLook: PinTableLook.Of(PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!, rows, continued: false),
            TextLayout: 1), Png);
    }

    private static PinSessionStore Store(TempWorkspace workspace) => new(workspace.Paths.PinSessionRoot, NullLogger.Instance);

    private static string ManifestPath(TempWorkspace workspace) => Path.Combine(workspace.Paths.PinSessionRoot, "session.json");

    private static string ReadManifest(TempWorkspace workspace) =>
        Encoding.UTF8.GetString(PinSessionProtection.Read(File.ReadAllBytes(ManifestPath(workspace)), PinSessionFilePurpose.Manifest, out _));

    // The store also reads the unprotected manifests of earlier versions.
    private static void WriteManifest(TempWorkspace workspace, JsonNode manifest) => File.WriteAllText(ManifestPath(workspace), manifest.ToJsonString());

    private sealed record EarlierSession(int SchemaVersion, List<EarlierPin> Pins);

    private sealed record EarlierPin(Guid Id, EarlierKind Kind, string? OriginalText, EarlierStyle? TextStyle);

    private enum EarlierKind { Image, Text, Table }

    private enum EarlierStyle { PlainText, Grid, Code, Markdown }
}
