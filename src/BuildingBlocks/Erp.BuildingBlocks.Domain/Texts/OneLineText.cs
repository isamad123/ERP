namespace Erp.BuildingBlocks.Domain.Texts;

/// <summary>A text of one line: a name, a title or a number that is written into a list, a form or a file (review point R-3795).</summary>
public static class OneLineText
{
    /// <summary>Whether the text has no control character and none of the two characters Unicode uses to end a line or a paragraph.</summary>
    public static bool Holds(string? text) => text is null || !text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
}
