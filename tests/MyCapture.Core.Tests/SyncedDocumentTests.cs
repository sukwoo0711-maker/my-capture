using MyCapture.Core.Capture;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>Office names a document in a synced folder by its web address; the capture should keep the file on this PC.</summary>
public sealed class SyncedDocumentTests
{
    private static readonly SyncedFolder Personal = new("https://d.docs.live.net", @"C:\Users\min\OneDrive", "0A1B2C3D4E5F6071");
    private static readonly SyncedFolder Work = new("https://contoso-my.sharepoint.com/personal/min_contoso_com/Documents/",
        @"C:\Users\min\OneDrive - Contoso");
    private static readonly SyncedFolder Team = new("https://contoso.sharepoint.com/sites/Team/Shared Documents/",
        @"C:\Users\min\Contoso\Team - Documents");
    private static readonly SyncedFolder[] All = [Personal, Work, Team];

    [Theory]
    // A personal account: the address continues with the account, which is not a folder here.
    [InlineData("https://d.docs.live.net/0a1b2c3d4e5f6071/문서/설계 사양.xlsx", "설계 사양.xlsx - Excel", @"C:\Users\min\OneDrive\문서\설계 사양.xlsx")]
    [InlineData("https://d.docs.live.net/a1b2c3d4e5f6071/%EB%AC%B8%EC%84%9C/%EC%84%A4%EA%B3%84%20%EC%82%AC%EC%96%91.xlsx", "설계 사양 - Excel",
        @"C:\Users\min\OneDrive\문서\설계 사양.xlsx")]
    [InlineData("https://d.docs.live.net/0A1B2C3D4E5F6071/Report.docx", "Report.docx  -  Read-Only - Word", @"C:\Users\min\OneDrive\Report.docx")]
    // A work account and a team library, with and without escaping.
    [InlineData("https://contoso-my.sharepoint.com/personal/min_contoso_com/Documents/2026/50% off #2.xlsx", "50% off #2.xlsx - Excel",
        @"C:\Users\min\OneDrive - Contoso\2026\50% off #2.xlsx")]
    [InlineData("https://Contoso.sharepoint.com/sites/team/Shared%20Documents/General/Deck.pptx", "Deck.pptx - PowerPoint",
        @"C:\Users\min\Contoso\Team - Documents\General\Deck.pptx")]
    public void FindsTheFileBehindTheAddress(string address, string title, string expected)
    {
        var asked = new List<string>();
        Assert.Equal(expected, SyncedDocument.LocalPath(address, title, All, path =>
        {
            asked.Add(path);
            return path == expected;
        }));
        Assert.Equal([expected], asked);
    }

    [Fact]
    public void AFolderSyncedByItself_LeavesOutWhatIsAboveItOnline()
    {
        SyncedFolder specs = Team with { LocalFolder = @"C:\Users\min\Contoso\Team - Specs" };
        const string address = "https://contoso.sharepoint.com/sites/Team/Shared Documents/Product/Specs/2026/Board.xlsx";
        const string expected = @"C:\Users\min\Contoso\Team - Specs\2026\Board.xlsx";
        Assert.Equal(expected, SyncedDocument.LocalPath(address, "Board.xlsx - Excel", [specs], path => path == expected));

        // A file of the same name elsewhere in the synced folder is another document.
        Assert.Empty(SyncedDocument.LocalPath(address, "Board.xlsx - Excel", [specs], path => path.EndsWith(@"Specs\Board.xlsx", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("https://d.docs.live.net/ffffffffffffffff/문서/설계 사양.xlsx", "설계 사양.xlsx - Excel")] // Another person's OneDrive.
    [InlineData("https://d.docs.live.net/0a1b2c3d4e5f6071", "0a1b2c3d4e5f6071 - Excel")]
    [InlineData("https://fabrikam.sharepoint.com/sites/Team/Shared Documents/Deck.pptx", "Deck.pptx - PowerPoint")]
    [InlineData("https://contoso.sharepoint.com/sites/Team2/Shared Documents/Deck.pptx", "Deck.pptx - PowerPoint")]
    [InlineData("https://contoso.sharepoint.com/sites/Team/Shared Documents/Deck.pptx", "Plan.pptx - PowerPoint")] // Another document's title.
    [InlineData("https://contoso.sharepoint.com/sites/Team/Shared Documents/Deck.pptx", "Deck2.pptx - PowerPoint")]
    [InlineData("https://contoso.sharepoint.com/sites/Team/Shared Documents/../../Deck.pptx", "Deck.pptx - PowerPoint")]
    [InlineData("https://contoso.sharepoint.com/sites/Team/Shared Documents/..%5C..%5CDeck.pptx", "Deck.pptx - PowerPoint")]
    [InlineData("ftp://contoso.sharepoint.com/sites/Team/Shared Documents/Deck.pptx", "Deck.pptx - PowerPoint")]
    [InlineData("Book1", "Book1 - Excel")]
    [InlineData(null, "Deck.pptx - PowerPoint")]
    public void AnythingUncertainStaysWithoutAPath(string? address, string title) =>
        Assert.Empty(SyncedDocument.LocalPath(address, title, All, _ => true));

    [Fact]
    public void AFileThatIsNotOnThisPcIsNotNamed()
    {
        const string address = "https://contoso.sharepoint.com/sites/Team/Shared Documents/Deck.pptx";
        Assert.Empty(SyncedDocument.LocalPath(address, "Deck.pptx - PowerPoint", All, _ => false));
        Assert.Empty(SyncedDocument.LocalPath(address, "Deck.pptx - PowerPoint", All, _ => throw new UnauthorizedAccessException()));
        Assert.Empty(SyncedDocument.LocalPath(address, "Deck.pptx - PowerPoint", [], _ => true));
    }
}
