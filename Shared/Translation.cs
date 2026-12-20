using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

namespace SubnauticaAutosave
{
    public enum DateTimeFormat
    {
        DMMMYYYY_24Hour,
        DMY_24Hour,
        YMD_24Hour,
        DMMMYYYY_12Hour,
        MDY_12Hour,
    }

    internal static class Translation
    {
        private static readonly Dictionary<DateTimeFormat, string> DateFormats = new Dictionary<DateTimeFormat, string>
        {
            [DateTimeFormat.DMMMYYYY_24Hour] = "dd MMMM yyyy - HH:mm",
            [DateTimeFormat.DMY_24Hour] = "dd.MM.yyyy - HH:mm",
            [DateTimeFormat.YMD_24Hour] = "yyyy.MM.dd - HH:mm",
            [DateTimeFormat.DMMMYYYY_12Hour] = "dd MMMM yyyy - hh:mm tt",
            [DateTimeFormat.MDY_12Hour] = "MM.dd.yyyy - hh:mm tt",
        };

    	private static readonly HashSet<string> LoggedMissingKeys = new HashSet<string>();

        private static void LogMissingKey(string source)
        {
            if (LoggedMissingKeys.Add(source))
            {
                ModPlugin.Instance.LogWarning($"Could not find translated string for `{source}`");
            }
        }

        internal static string Translate(this string source)
        {
            if (Language.main.TryGet(source, out string translated))
            {
                return translated;
            }

            LogMissingKey(source);
            return source;
        }

        internal static string FormatTranslate(this string source, params object[] args)
        {
            string basic = source.Translate();

            if (args != null && args.Length > 0)
            {
                try
                {
                    return string.Format(basic, args);
                }
                catch (Exception ex)
                {
                    ModPlugin.Instance.LogError($"Failed to format '{source}': {ex}");
                }
            }

            return basic;
        }

        internal static string TryFormatTranslate(this string source, params object[] args)
        {
            if (!Language.main.TryGet(source, out string basic))
            {
                return null;
            }

            if (args == null || args.Length == 0)
            {
                return basic;
            }

            try
            {
                return string.Format(basic, args);
            }
            catch (Exception ex)
            {
                ModPlugin.Instance.LogMessage($"Failed to format '{source}': {ex}");
                return null;
            }
        }

        internal static string GetCustomDateFormat(DateTime dateTime)
        {
            CultureInfo culture = Language.main.CurrentCulture;

#if DEBUG
            ModPlugin.Instance.LogMessage($"culture == {culture}.");
#endif

            string customFormat = DateFormats[ModPlugin.options.CustomDateTimeFormat];
            string formattedDate = dateTime.ToString(customFormat, culture);

#if DEBUG
            ModPlugin.Instance.LogMessage($"GetCustomDateFormat == {formattedDate}.");
#endif

            return formattedDate;
        }
    }
}
