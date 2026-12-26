using System;

namespace IdemFlow.SqlServer
{
    /// <summary>
    /// Validates and bracket-quotes SQL Server identifiers composed of ASCII letters, digits, and underscores.
    /// </summary>
    public static class SqlIdentifier
    {
        /// <summary>Maximum SQL Server identifier length (sysname).</summary>
        public const int MaxLength = 128;

        /// <summary>Returns <c>true</c> when <paramref name="name"/> is a non-empty identifier within <see cref="MaxLength"/> characters.</summary>
        public static bool IsValid(string? name)
        {
            if (string.IsNullOrEmpty(name) || name!.Length > MaxLength)
            {
                return false;
            }

            if (IsAsciiDigit(name[0]))
            {
                return false;
            }

            foreach (char c in name)
            {
                if (!IsAllowedChar(c))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Returns <c>true</c> when <paramref name="value"/> is empty or contains only identifier characters.</summary>
        public static bool IsValidFragment(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return true;
            }

            if (value!.Length > MaxLength)
            {
                return false;
            }

            foreach (char c in value)
            {
                if (!IsAllowedChar(c))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Validates <paramref name="name"/> and returns it unchanged.</summary>
        /// <exception cref="ArgumentException">The identifier is empty, too long, or contains forbidden characters.</exception>
        public static string Validate(string? name, string parameterName)
        {
            if (!IsValid(name))
            {
                throw new ArgumentException(
                    "SQL identifier '" + (name ?? "<null>") + "' is invalid. Use 1-" + MaxLength +
                    " ASCII letters, digits, or underscores, not starting with a digit.",
                    parameterName);
            }

            return name!;
        }

        /// <summary>Validates <paramref name="name"/> and wraps it in square brackets.</summary>
        public static string Quote(string name) => "[" + Validate(name, nameof(name)) + "]";

        private static bool IsAllowedChar(char c) =>
            (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || IsAsciiDigit(c) || c == '_';

        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';
    }
}
