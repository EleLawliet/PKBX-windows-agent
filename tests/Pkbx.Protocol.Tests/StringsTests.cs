namespace Pkbx.Protocol.Tests;

public class StringsTests
{
    [Fact]
    public void Render_fills_each_placeholder_once()
    {
        // a staff message is shown as written, even when it looks like a placeholder itself
        var strings = new Strings("es-EC", "s1", new Dictionary<string, string> { ["notice.staff"] = "{text}" });

        var text = strings.Render("notice.staff", new Dictionary<string, string> { ["text"] = "{minutes} gratis", ["minutes"] = "5" });

        Assert.Equal("{minutes} gratis", text);
    }

    [Fact]
    public void Render_leaves_unknown_placeholders_as_they_are()
    {
        var strings = new Strings("es-EC", "s1", new Dictionary<string, string> { ["k"] = "{a} y {b}" });
        Assert.Equal("1 y {b}", strings.Render("k", new Dictionary<string, string> { ["a"] = "1" }));
    }
}
