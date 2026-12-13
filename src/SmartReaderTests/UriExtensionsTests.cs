using Xunit;
using SmartReader;
using System;

namespace SmartReaderTests
{
    public class UriExtensionsTests
    {
        [Fact]
        public void TestToAbsoluteURIDoesNotCrashWithEmptyURI()
        {
            var uri = new Uri("https://example.org/");
            Assert.Equal("https://example.org/", uri.ToAbsoluteURI(""));
        }

        [Fact]
        public void TestCredentialedBaseUriDoesNotLeakUserInfo()
        {
            var uri = new Uri("https://user:password@example.org:8443/articles/page");

            Assert.Equal("https://example.org:8443", uri.GetBase());
            Assert.Equal("https://example.org:8443/images/image.png", uri.ToAbsoluteURI("/images/image.png"));
        }
    }
}
