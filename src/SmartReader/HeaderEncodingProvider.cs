using AngleSharp.Browser;
using System;
using System.Collections.Generic;
using System.Text;

namespace SmartReader
{
    internal class HeaderEncodingProvider : IEncodingProvider
    {
        private string _charset;
        public HeaderEncodingProvider(string charset)
        {
            _charset = charset;
        }

        public Encoding Suggest(string locale)
        {
            // this method will return the provided encoding whatever the current locale;
            // if the charset is not a valid encoding name, fall back to UTF-8,
            // which is the default used by AngleSharp anyway
            return GetEncodingOrUtf8(_charset);
        }

        internal static Encoding GetEncodingOrUtf8(string charset)
        {
            try
            {
                var encoding = Encoding.GetEncoding(charset);
                return encoding.CodePage == 65000 ? Encoding.UTF8 : encoding;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException)
            {
                return Encoding.UTF8;
            }
        }
    }
}
