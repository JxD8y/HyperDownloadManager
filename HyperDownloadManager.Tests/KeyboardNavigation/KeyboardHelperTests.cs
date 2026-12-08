using HyperDownloadManager.Utils;

namespace HyperDownloadManager.Tests.KeyboardNavigation
{
    public class KeyboardHelperTests
    {
        [Theory]
        [InlineData("https://example.com/file.zip", "https://example.com/file.zip")]
        [InlineData("  http://cdn.example.org/archive.tar.gz?token=abc  ", "http://cdn.example.org/archive.tar.gz?token=abc")]
        [InlineData("ftp://files.example.net/image.iso", "ftp://files.example.net/image.iso")]
        [InlineData("https://example.com/a.bin\r\nhttps://example.com/b.bin", "https://example.com/a.bin")]
        public void TryExtractUrl_AcceptsValidDownloadUrls(string rawInput, string expectedUrl)
        {
            bool result = KeyboardHelper.TryExtractUrl(rawInput, out string? validUrl);

            Assert.True(result);
            Assert.Equal(expectedUrl, validUrl);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   \r\n  ")]
        [InlineData("just some plain text")]
        [InlineData("helloworld")]
        [InlineData("file:///C:/Users/test/file.zip")]
        [InlineData("mailto:user@example.com")]
        [InlineData("javascript:alert(1)")]
        public void TryExtractUrl_RejectsNonUrlAndUnsupportedSchemes(string? rawInput)
        {
            bool result = KeyboardHelper.TryExtractUrl(rawInput, out string? validUrl);

            Assert.False(result);
            Assert.Null(validUrl);
        }

        [Fact]
        public void ExtractUrls_ParsesMultilineInputAndFiltersInvalidLines()
        {
            string multiline =
                "https://example.com/one.zip\r\n" +
                "not a url\n" +
                "  http://cdn.example.org/two.tar.gz  \r\n" +
                "ftp://files.example.net/three.iso\n" +
                "https://example.com/one.zip\n" +
                "mailto:test@example.com";

            List<string> urls = KeyboardHelper.ExtractUrls(multiline);

            Assert.Equal(4, urls.Count);
            Assert.Equal("https://example.com/one.zip", urls[0]);
            Assert.Equal("http://cdn.example.org/two.tar.gz", urls[1]);
            Assert.Equal("ftp://files.example.net/three.iso", urls[2]);
            Assert.Equal("https://example.com/one.zip", urls[3]);
        }

        [Theory]
        [InlineData(0, 3, 1)]
        [InlineData(1, 3, 2)]
        [InlineData(2, 3, 0)]
        [InlineData(0, 1, 0)]
        [InlineData(-1, 3, 0)]
        [InlineData(5, 3, 0)]
        [InlineData(0, 0, -1)]
        public void GetNextCircularIndex_WrapsAroundProperly(int current, int count, int expected)
        {
            int actual = KeyboardHelper.GetNextCircularIndex(current, count);

            Assert.Equal(expected, actual);
        }

        [Theory]
        [InlineData(-1, 4, 1, 0)]
        [InlineData(-1, 4, -1, 3)]
        [InlineData(0, 4, 1, 1)]
        [InlineData(3, 4, 1, 3)]
        [InlineData(0, 4, -1, 0)]
        [InlineData(2, 4, -1, 1)]
        [InlineData(0, 0, 1, -1)]
        public void GetNextListIndex_NavigatesAndClampsBounds(int current, int count, int delta, int expected)
        {
            int actual = KeyboardHelper.GetNextListIndex(current, count, delta);

            Assert.Equal(expected, actual);
        }
    }
}
