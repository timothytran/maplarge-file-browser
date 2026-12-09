using TestProject.FileBrowser;

namespace TestProject.Tests;

public sealed class SearchQueryTests {
    [Theory]
    [InlineData("report", "Annual-Report.pdf", false, true)]
    [InlineData("report", "summary.pdf", false, false)]
    [InlineData("annual report", "annual-report.pdf", false, true)]      // every term must match
    [InlineData("annual report", "annual.pdf", false, false)]
    [InlineData("\"annual report\"", "annual-report.pdf", false, false)] // a quoted phrase is one term
    [InlineData("\"annual report\"", "My annual report.docx", false, true)]
    [InlineData("*.cs", "Program.cs", false, true)]
    [InlineData("*.cs", "Program.csproj", false, false)]
    [InlineData("img_??.png", "IMG_01.PNG", false, true)]
    [InlineData("ext:pdf", "a.PDF", false, true)]
    [InlineData("ext:pdf,docx", "a.docx", false, true)]
    [InlineData("ext:pdf", "pdf", true, false)]                          // folders have no extension
    [InlineData("type:folder", "docs", true, true)]
    [InlineData("type:folder", "docs.txt", false, false)]
    [InlineData("type:file report", "report", true, false)]
    public void Matches_names(string query, string name, bool isDirectory, bool expected) =>
        Assert.Equal(expected, SearchQuery.Parse(query).IsMatch(name, isDirectory));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("type:banana")]
    public void Rejects_empty_or_bad_queries(string query) =>
        Assert.Throws<FileBrowserException>(() => SearchQuery.Parse(query));

    [Fact]
    public void Tokenize_keeps_quoted_phrases_and_tolerates_a_missing_quote() {
        Assert.Equal(["a", "b c", "d"], SearchQuery.Tokenize("a \"b c\" d").Select(t => t.Term));
        Assert.Equal(["a", "b c"], SearchQuery.Tokenize("a \"b c").Select(t => t.Term));
    }
}
