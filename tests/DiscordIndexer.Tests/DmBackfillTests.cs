using System.Text.Json;

public class DmBackfillTests
{
    [Fact]
    public void MissingListDoesNotOptIn()
    {
        Assert.Empty(DmBackfill.ParseChannelIds(" "));
    }

    [Fact]
    public void ParsesAndDeduplicatesExplicitChannelIds()
    {
        Assert.Equal(new[] { "123", "456" }, DmBackfill.ParseChannelIds("123, 456, 123"));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("123/../456")]
    [InlineData("123,")]
    [InlineData("0")]
    [InlineData("0123")]
    [InlineData("18446744073709551616")]
    public void RejectsInvalidIds(string value)
    {
        Assert.Throws<ArgumentException>(() => DmBackfill.ParseChannelIds(value));
    }

    [Theory]
    [InlineData("""{"id":"123","type":1}""", true)]
    [InlineData("""{"id":"124","type":1}""", false)]
    [InlineData("""{"id":"123","type":0}""", false)]
    [InlineData("""{"id":"123","type":3}""", false)]
    [InlineData("""{"id":"123","type":"1"}""", false)]
    [InlineData("""{"id":"123","type":1.7}""", false)]
    [InlineData("""{"id":"123"}""", false)]
    [InlineData("[]", false)]
    public void AcceptsOnlyMatchingDirectMessageChannels(string json, bool expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, DmBackfill.IsDirectMessageChannel(doc.RootElement, "123"));
    }
}
