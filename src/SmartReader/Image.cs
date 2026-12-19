using System;

namespace SmartReader
{
    /// <summary>
    /// Metadata for images found in the parsed article
    /// </summary>
    public class Image
    {
        /// <value>The original URI of the source</value>
        public Uri? Source { get; set; }

        /// <value>The size in bytes of the image</value>
        public long Size { get; set; }

        /// <value>The value of the attribute title of &lt;img&gt; tag</value>
        public string? Title { get; set; }

        /// <value>The value of the attribute alt of &lt;img&gt; tag</value>
        public string? Description { get; set; }

        /// <summary>
        /// Convert an image in a data URI string
        /// </summary>
        /// <param name="mimeType">The mime type of the image, taken from the response that provided it</param>
        /// <param name="bytes">The actual binary content of the image</param>
        internal static string ConvertImageToDataUri(string mimeType, byte[] bytes)
        {
            return $"data:{mimeType};base64,{Convert.ToBase64String(bytes)}";
        }
    }
}