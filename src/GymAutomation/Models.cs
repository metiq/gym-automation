namespace GymAutomation;

/// <summary>What a <see cref="PartnerCheckIn"/> row stands for. Partners pay for the two kinds differently.</summary>
public enum PartnerCheckInKind
{
    /// <summary>One visit, paid per visit.</summary>
    Visit = 0,

    /// <summary>The purchase of a monthly subscription, paid once per period. Not a visit.</summary>
    Subscription = 1,
}

/// <summary>One item that a partner pays the gym for: a member visit or, see <see cref="Kind"/>, a subscription.</summary>
public sealed record PartnerCheckIn
{
    /// <summary>Name of the partner that reported the visit, equal to <see cref="IPartnerConnector.Partner"/>.</summary>
    public required string Partner { get; init; }

    /// <summary>The partner's own id for this visit or booking. Unique per partner.</summary>
    public required string Id { get; init; }

    /// <summary>Whether this is a visit (the default) or a monthly subscription.</summary>
    public PartnerCheckInKind Kind { get; init; }

    /// <summary>Visit date as the partner records it (the gym's local date).</summary>
    public required DateOnly Date { get; init; }

    /// <summary>Exact check-in time, when the partner provides one.</summary>
    public DateTimeOffset? CheckedInAt { get; init; }

    /// <summary>Member's display name as the partner reports it. May be empty.</summary>
    public required string MemberName { get; init; }

    /// <summary>The partner's id for the member, when it provides one.</summary>
    public string? MemberId { get; init; }

    /// <summary>Member email, when the partner provides one.</summary>
    public string? MemberEmail { get; init; }

    /// <summary>Member phone number, when the partner provides one.</summary>
    public string? MemberPhone { get; init; }

    /// <summary>The booked activity, when the partner provides one.</summary>
    public string? Activity { get; init; }

    /// <summary>
    /// Amount the partner pays the gym for this visit, when the partner reports it, in the partner's currency
    /// (see the provider's documentation).
    /// </summary>
    public decimal? Price { get; init; }
}

/// <summary>An inclusive range of local dates.</summary>
public readonly record struct DateRange
{
    /// <summary>Creates a range from <paramref name="from"/> to <paramref name="to"/>, both included.</summary>
    /// <exception cref="ArgumentException"><paramref name="to"/> is before <paramref name="from"/>.</exception>
    public DateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new ArgumentException($"Range end {to:yyyy-MM-dd} is before its start {from:yyyy-MM-dd}.");
        From = from;
        To = to;
    }

    /// <summary>First day of the range.</summary>
    public DateOnly From { get; }

    /// <summary>Last day of the range (included).</summary>
    public DateOnly To { get; }

    /// <summary>Whether <paramref name="date"/> falls inside the range.</summary>
    public bool Contains(DateOnly date) => date >= From && date <= To;

    /// <summary>A range covering one day.</summary>
    public static DateRange Day(DateOnly day) => new(day, day);

    /// <summary>A range covering one calendar month.</summary>
    public static DateRange Month(int year, int month)
    {
        var first = new DateOnly(year, month, 1);
        return new(first, first.AddMonths(1).AddDays(-1));
    }

    /// <summary><c>2026-11-01..2026-11-30</c>, or a single date for a one-day range.</summary>
    public override string ToString() => From == To ? $"{From:yyyy-MM-dd}" : $"{From:yyyy-MM-dd}..{To:yyyy-MM-dd}";
}
