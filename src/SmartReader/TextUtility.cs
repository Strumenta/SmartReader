using System;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Text;

namespace SmartReader
{
    internal static class TextUtility
    {
        internal static int CountWordsSeparatedByComma(ReadOnlySpan<char> text)
        {
            int commaCount = 0;
            int commaIndex;

            while ((commaIndex = text.IndexOf(',')) > -1)
            {
                text = text.Slice(commaIndex + 1);

                commaCount++;
            }

            return commaCount + 1;
        }

        /// <summary>
        /// Remove invisible characters that can be used to smuggle content or spoof text:
        /// bidi controls (U+202A-U+202E, U+2066-U+2069), Unicode tag characters
        /// (U+E0000-U+E007F, "ASCII smuggling"), zero-width space U+200B, word joiner
        /// U+2060 and U+FEFF. ZWJ/ZWNJ (U+200C/U+200D) and soft hyphen are kept because
        /// they are required by Persian/Indic scripts and emoji.
        /// </summary>
        internal static string StripInvisibleCharacters(string text)
        {
            int firstBad = -1;

            for (int i = 0; i < text.Length; i++)
            {
                if (IsTargetedInvisibleChar(text, i))
                {
                    firstBad = i;
                    break;
                }
            }

            if (firstBad < 0)
                return text;

            var sb = new StringBuilder(text.Length);
            sb.Append(text, 0, firstBad);

            for (int i = firstBad + 1; i < text.Length; i++)
            {
                if (!IsTargetedInvisibleChar(text, i))
                    sb.Append(text[i]);
            }

            return sb.ToString();
        }

        private static bool IsTargetedInvisibleChar(string text, int index)
        {
            char c = text[index];

            // bidi embedding/override/isolate controls (U+202A-U+202E, U+2066-U+2069),
            // zero-width space (U+200B), word joiner (U+2060), zero-width no-break space (U+FEFF)
            if ((c >= '\u202A' && c <= '\u202E')
                || (c >= '\u2066' && c <= '\u2069')
                || c == '\u200B'
                || c == '\u2060'
                || c == '\uFEFF')
                return true;

            // Unicode tag characters U+E0000-U+E007F are surrogate pairs in UTF-16:
            // high surrogate DB40 followed by low surrogate DC00-DC7F
            if (c == '\uDB40' && index + 1 < text.Length && text[index + 1] >= '\uDC00' && text[index + 1] <= '\uDC7F')
                return true;

            // the low surrogate half of a tag character pair
            if (c >= '\uDC00' && c <= '\uDC7F' && index > 0 && text[index - 1] == '\uDB40')
                return true;

            return false;
        }

        internal static string CleanXmlName(this string str)
        {
            if (str.Length > 0)
            {
                StringBuilder sb = new StringBuilder();
                int startI = 0;
                // Characters that are valid as part of the name might be invalid at the start.
                // We need to make sure the first new character is valid
                while(startI < str.Length && !str[startI].IsXmlNameStart())
                {
                    startI++;
                }                               

                for (var i = startI; i < str.Length; i++)
                {
                    if (str[i].IsXmlName())
                    {
                        sb.Append(str[i]);
                    }
                }

                return sb.ToString();
            }
            else
                return str;
        }
    }
}
