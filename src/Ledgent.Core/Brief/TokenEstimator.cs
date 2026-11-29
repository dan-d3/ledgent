namespace Ledgent.Core.Brief;

/// <summary>
/// The declared token estimator. SPEC.md §4.1 requires a brief to respect a budget
/// without naming a tokenizer, which Appendix B item 5 records as an open issue: two
/// implementations cannot agree on "fits in 2000 tokens" without agreeing on this.
///
/// Declared behaviour, so it can be reimplemented exactly: ceiling of character count
/// divided by 3.5. That is deliberately conservative — real English averages closer to
/// four characters per token, so this over-reserves by roughly 15% and will fit slightly
/// fewer entries than strictly necessary. Over-reserving keeps the hard guarantee in
/// §4.1 ("MUST NOT exceed token_budget") true for every tokenizer in common use.
/// </summary>
public static class TokenEstimator
{
    public const double CharsPerToken = 3.5;

    public const string Name = "ledgent-chars/3.5";

    public static int Estimate(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return (int)Math.Ceiling(text.Length / CharsPerToken);
    }
}
