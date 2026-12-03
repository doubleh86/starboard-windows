using Starboard.Modules.Terminal.Contracts;

namespace Starboard.Modules.Terminal.Application;

internal static class TerminalSavedCommandValidator
{
    internal static TerminalSavedCommandStatus Validate(string? name, string? text, out string normalizedName)
    {
        normalizedName = string.Empty;
        if (name is null || IsSingleLine(name) == false)
        {
            return TerminalSavedCommandStatus.InvalidName;
        }

        normalizedName = name.Trim();
        if (normalizedName.Length == 0 || normalizedName.Length > TerminalSavedCommandsContract.MaximumNameCharacters)
        {
            return TerminalSavedCommandStatus.InvalidName;
        }

        if (IsValidText(text) == false)
        {
            return TerminalSavedCommandStatus.InvalidText;
        }

        return TerminalSavedCommandStatus.Succeeded;
    }

    internal static bool IsValidText(string? text)
    {
        return text is not null && text.Length <= TerminalSavedCommandsContract.MaximumTextCharacters &&
               string.IsNullOrWhiteSpace(text) == false && IsSingleLine(text) == true;
    }

    private static bool IsSingleLine(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsControl(character) == true || character is '\u2028' or '\u2029')
            {
                return false;
            }

            if (char.IsSurrogate(character) == true)
            {
                if (char.IsSurrogatePair(value, index) == false)
                {
                    return false;
                }

                index++;
            }
        }

        return true;
    }
}
