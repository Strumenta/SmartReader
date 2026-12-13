using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SmartReader
{
    internal static class TimeToReadCalculator
    {
        private static readonly Dictionary<string, int> charactersMinute = new()
        {
            { "Arabic", 612 },
            { "Chinese", 255 },
            { "Dutch", 978 },
            { "English", 987 },
            { "Finnish", 1078 },
            { "French", 998 },
            { "German", 920 },
            { "Hebrew", 833 },
            { "Italian", 950 },
            { "Japanese", 357 },
            { "Korean", 600 },
            { "Polish", 916 },
            { "Portuguese", 913 },
            { "Swedish", 917 },
            { "Slovenian", 885 },
            { "Spanish", 1025 },
            { "Russian", 986 },
            { "Turkish", 1054 }
        };

        // values are based on http://iovs.arvojournals.org/article.aspx?articleid=2166061
        // except Korean, which is not covered by that research: it is based on
        // Brysbaert (2019), https://doi.org/10.1016/j.jml.2019.104047 (226 eojeol/min,
        // i.e., space-delimited words) and on
        // https://doi.org/10.3341/jkos.2016.57.4.642 (202.3 eojeol/min);
        // with an average of ~2.9 characters per eojeol this gives roughly 600 characters/min

        public static TimeSpan Calculate(Article article)
        {
            if (string.IsNullOrEmpty(article.TextContent))
            {
                return TimeSpan.Zero;
            }

            int weight = GetWeight(article);

            int letterCount = article.Element?.TextContent.Count(x => x != ' ' && !char.IsPunctuation(x)) ?? 0;

            // integer division would systematically underestimate the time
            // (e.g. 1.9 minutes -> 1); round to the nearest minute instead
            var minutes = Math.Max(1, Math.Round(letterCount / (double)weight, MidpointRounding.AwayFromZero));

            return TimeSpan.FromMinutes(minutes);
        }

        private static int GetWeight(Article article)
        {
            CultureInfo culture = CultureInfo.InvariantCulture;

            if (!string.IsNullOrEmpty(article.Language))
            {
                try
                {
                    culture = new CultureInfo(article.Language);
                }
                catch (CultureNotFoundException)
                { }
            }

            var cpm = charactersMinute.FirstOrDefault(x => culture.EnglishName.StartsWith(x.Key, StringComparison.Ordinal));

            // 960 is the average excluding the three outliers languages
            int weight = cpm.Value > 0 ? cpm.Value : 960;

            return weight;
        }
    }
}
