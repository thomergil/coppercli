using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;

namespace coppercli.Core.Util
{
    public static class GrblCodeTranslator
    {
        static Dictionary<int, string> GrblErrors = new Dictionary<int, string>();
        static Dictionary<int, string> GrblAlarms = new Dictionary<int, string>();

        /// <summary>Setting name, unit and description, keyed by the $n number.</summary>
        public static Dictionary<int, Tuple<string, string, string>> Settings = new Dictionary<int, Tuple<string, string, string>>();

        // The receive thread and the runs both look codes up, and the first lookup loads the
        // code tables.
        private static readonly object InitLock = new();
        private static volatile bool _initialized = false;

        /// <summary>
        /// Reads a quoted-CSV resource into a dictionary keyed by its first column.
        /// </summary>
        private static void LoadCsvResource<T>(
            Dictionary<int, T> dict, string resourceName, Regex lineParser, Func<Match, T> build)
        {
            try
            {
                string content = LoadEmbeddedResource(resourceName);
                if (string.IsNullOrEmpty(content))
                {
                    return;
                }

                foreach (Match m in lineParser.Matches(content))
                {
                    try
                    {
                        dict[int.Parse(m.Groups[1].Value)] = build(m);
                    }
                    catch
                    {
                        // One malformed line must not cost the whole table.
                    }
                }
            }
            catch (Exception ex)
            {
                Controllers.ControllerLog.Log($"Could not read {resourceName}: {ex.Message}");
            }
        }

        private static readonly Regex ErrorLineParser =
            new(@"""([0-9]+)"",""[^\n\r""]*"",""([^\n\r""]*)""");

        private static readonly Regex SettingLineParser =
            new(@"""([0-9]+)"",""([^\n\r""]*)"",""([^\n\r""]*)"",""([^\n\r""]*)""");

        private static void LoadErr(Dictionary<int, string> dict, string resourceName)
            => LoadCsvResource(dict, resourceName, ErrorLineParser, m => m.Groups[2].Value);

        private static void LoadSettings(Dictionary<int, Tuple<string, string, string>> dict, string resourceName)
            => LoadCsvResource(dict, resourceName, SettingLineParser,
                m => Tuple.Create(m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value));

        private static string LoadEmbeddedResource(string resourceName)
        {
            var assembly = Assembly.GetExecutingAssembly();
            var fullName = $"coppercli.Core.Resources.{resourceName}";

            using (Stream stream = assembly.GetManifestResourceStream(fullName))
            {
                if (stream == null)
                {
                    // A build that copied the CSVs beside the binary rather than embedding
                    // them.
                    string basePath = AppContext.BaseDirectory;
                    string filePath = Path.Combine(basePath, "Resources", resourceName);
                    if (System.IO.File.Exists(filePath))
                    {
                        return System.IO.File.ReadAllText(filePath);
                    }
                    return null;
                }

                using (StreamReader reader = new StreamReader(stream))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        public static void Initialize()
        {
            if (_initialized)
            {
                return;
            }

            lock (InitLock)
            {
                if (_initialized)
                {
                    return;
                }

                LoadErr(GrblErrors, "grbl_error_codes_en_US.csv");
                LoadErr(GrblAlarms, "grbl_alarm_codes_en_US.csv");
                LoadSettings(Settings, "grbl_setting_codes_en_US.csv");

                _initialized = true;
            }

            // Logged, not printed: Initialize first runs on the first error or alarm, and
            // console output would draw over the screen shown then.
            Controllers.ControllerLog.Log("Loaded GRBL Code Database");
        }

        /// <summary>
        /// The sentence behind a bare GRBL code, or a readable stand-in when the code is
        /// not in the table.
        /// </summary>
        public static string GetErrorMessage(int errorCode, bool alarm)
        {
            Initialize();

            var dict = alarm ? GrblAlarms : GrblErrors;

            return dict.TryGetValue(errorCode, out string message)
                ? message
                : string.Format(
                    alarm ? Constants.ErrorUnknownGrblAlarm : Constants.ErrorUnknownGrblError,
                    errorCode);
        }

        // ASCII digits only: \d also matches other scripts' digits, which int parsing refuses.
        private static readonly Regex ErrorExp = CodeAfter(GrblProtocol.ResponseErrorPrefix);
        private static readonly Regex AlarmExp = CodeAfter(GrblProtocol.ResponseAlarmCodePrefix);

        private static Regex CodeAfter(string prefix) => new(Regex.Escape(prefix) + "([0-9]+)");

        /// <summary>
        /// Replaces every bare code in a line from the machine with what it means. A number too
        /// large to be a code is left as it came, so a garbled line cannot throw on the thread
        /// that reads the machine.
        /// </summary>
        public static string ExpandError(string error)
        {
            Initialize();

            string expanded = ErrorExp.Replace(error, m => Expand(m, alarm: false));

            return AlarmExp.Replace(expanded, m => Expand(m, alarm: true));
        }

        private static string Expand(Match code, bool alarm) =>
            int.TryParse(code.Groups[1].Value, out int n) ? GetErrorMessage(n, alarm) : code.Value;
    }
}
