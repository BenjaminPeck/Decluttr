using System.Globalization;
using Decluttr.Core.Formatting;

namespace Decluttr.Core.Tests.Formatting;

public class ByteSizeTests
{
    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1L, "1 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(1048576L, "1 MB")]
    [InlineData(13314398618L, "12.4 GB")]
    [InlineData(1099511627776L, "1 TB")]
    public void Format_UsesBinaryUnits(long bytes, string expected)
    {
        Assert.Equal(expected, ByteSize.Format(bytes, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Format_CarriesRoundingUpToNextUnit()
    {
        // 1023.96 KB would round to "1024 KB"; it should read "1 MB".
        Assert.Equal("1 MB", ByteSize.Format(1048535, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Format_RejectsNegativeSizes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteSize.Format(-1));
    }
}
