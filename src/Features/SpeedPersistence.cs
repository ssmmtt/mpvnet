
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using static mpvnet.Global;

namespace mpvnet
{
    /// <summary>Persist playback speed to/from mpv.conf global section (not hold-boost).</summary>
    public static class SpeedPersistence
    {
        public const double MinSpeed = 0.01;
        public const double MaxSpeed = 100.0;

        static bool IsProfileHeader(string trimmed)
        {
            return trimmed.Length >= 2 && trimmed[0] == '[' && trimmed.IndexOf(']') > 0;
        }

        static bool TryParseSpeedLine(string trimmed, out string valuePart)
        {
            valuePart = null;

            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("#"))
                return false;

            int eq = trimmed.IndexOf('=');
            if (eq < 0)
                return false;

            string key = trimmed.Substring(0, eq).Trim().TrimStart('-');
            if (!string.Equals(key, "speed", StringComparison.OrdinalIgnoreCase))
                return false;

            string val = trimmed.Substring(eq + 1).Trim();
            int comment = val.IndexOf('#');
            if (comment >= 0 && !val.StartsWith("'") && !val.StartsWith("\""))
                val = val.Substring(0, comment).Trim();

            valuePart = val.Trim('\'', '"');
            return true;
        }

        public static double? Read(string confPath)
        {
            if (!File.Exists(confPath))
                return null;

            bool inSection = false;
            double? result = null;

            foreach (string line in File.ReadAllLines(confPath))
            {
                string trimmed = line.Trim();

                if (IsProfileHeader(trimmed))
                {
                    inSection = !string.Equals(trimmed, "[default]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (inSection)
                    continue;

                if (TryParseSpeedLine(trimmed, out string val) &&
                    double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double speed))
                {
                    result = Clamp(speed);
                }
            }

            return result;
        }

        public static void Write(string confPath, double speed)
        {
            speed = Clamp(speed);
            string speedLine = "speed = " + speed.ToString("0.######", CultureInfo.InvariantCulture);
            var lines = new List<string>();
            bool found = false;
            bool inSection = false;
            int firstSectionIndex = -1;

            if (File.Exists(confPath))
            {
                foreach (string line in File.ReadAllLines(confPath))
                {
                    string trimmed = line.Trim();

                    if (IsProfileHeader(trimmed))
                    {
                        bool isDefault = string.Equals(trimmed, "[default]", StringComparison.OrdinalIgnoreCase);
                        if (!isDefault && firstSectionIndex < 0)
                            firstSectionIndex = lines.Count;
                        inSection = !isDefault;
                        lines.Add(line);
                        continue;
                    }

                    if (!inSection && TryParseSpeedLine(trimmed, out _))
                    {
                        if (!found)
                        {
                            lines.Add(speedLine);
                            found = true;
                        }
                        continue;
                    }

                    lines.Add(line);
                }
            }

            if (!found)
            {
                if (firstSectionIndex >= 0)
                {
                    int insertAt = firstSectionIndex;
                    while (insertAt > 0 && string.IsNullOrWhiteSpace(lines[insertAt - 1]))
                        insertAt--;

                    lines.Insert(insertAt, speedLine);
                    if (insertAt + 1 < lines.Count && !string.IsNullOrWhiteSpace(lines[insertAt + 1]))
                        lines.Insert(insertAt + 1, "");
                }
                else
                {
                    if (lines.Count > 0 && lines[lines.Count - 1] != "")
                        lines.Add("");
                    lines.Add(speedLine);
                }
            }

            File.WriteAllText(confPath, string.Join(BR, lines) + BR);
        }

        public static double Clamp(double speed)
        {
            if (double.IsNaN(speed) || double.IsInfinity(speed) || speed <= 0)
                return 1.0;
            if (speed < MinSpeed) return MinSpeed;
            if (speed > MaxSpeed) return MaxSpeed;
            return speed;
        }
    }
}
