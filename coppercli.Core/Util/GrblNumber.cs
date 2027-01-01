using System;
using System.Globalization;

namespace coppercli.Core.Util
{
    /// <summary>
    /// Reads a number as GRBL writes one: an optional sign, digits and a decimal point. Text
    /// such as "NaN" or "Infinity", an exponent, and a value too large for a double are
    /// refused, so no position, offset or setting read from the machine is ever non-finite.
    /// </summary>
    public static class GrblNumber
    {
        private const NumberStyles Style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

        public static bool TryParse(string text, out double value) =>
            double.TryParse(text, Style, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);

        /// <exception cref="FormatException">The text is not a finite number as GRBL writes one.</exception>
        public static double Parse(string text)
        {
            if (!TryParse(text, out double value))
            {
                throw new FormatException($"'{text}' is not a number GRBL would send");
            }

            return value;
        }
    }
}
