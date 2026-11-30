namespace Yawble.Core.Hosting;

/// <summary>
/// A reference one service holds to a service that is made after it: the first is constructed with a function that
/// reads this, and the composition binds it once the second exists. <see cref="WiringCheck"/> names it when it was
/// never bound.
/// </summary>
/// <param name="member">What the reference is, as the wiring check names it ("CloudLink's dispatcher").</param>
/// <param name="boundBy">The method of the composition that binds it.</param>
public sealed class Late<T>(string member, string boundBy) where T : class
{
    private T? _value;

    public string Member => member;

    public string BoundBy => boundBy;

    public bool IsBound => _value is not null;

    /// <summary>The bound service, or null while there is none: for a holder that has an answer of its own until then.</summary>
    public T? OrNull => _value;

    /// <summary>The bound service. A holder that cannot work without it reads this.</summary>
    public T Value => _value ?? throw new CoreWiringException([WiringCheck.Describe(member, boundBy)]);

    public void Bind(T value) => _value = value;
}

/// <summary>The core's services are not wired completely: <see cref="Missing"/> names each member that is not set.</summary>
public sealed class CoreWiringException(IReadOnlyList<string> missing)
    : InvalidOperationException("The core's services are not wired completely: " + string.Join("; ", missing) + ".")
{
    public IReadOnlyList<string> Missing { get; } = missing;
}

/// <summary>
/// The list of the members a composition sets after construction, each with whether it is set. A required member that
/// is not set stops the start (<see cref="Verify"/>); an optional one is listed with the reason it may be absent.
/// </summary>
public sealed class WiringCheck
{
    /// <summary>One late-bound member: who sets it, whether this start needs it, and whether it is set.</summary>
    /// <param name="AbsentWhen">For an optional member: when it is legitimately absent. Null for a required one.</param>
    public sealed record Entry(string Member, string BoundBy, bool Required, bool IsSet, string? AbsentWhen);

    private readonly List<Entry> _entries = [];

    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>The required members that are not set, each as <see cref="Describe"/> words it.</summary>
    public IReadOnlyList<string> Missing => [.. _entries.Where(e => e.Required && !e.IsSet).Select(e => Describe(e.Member, e.BoundBy))];

    public static string Describe(string member, string boundBy) => $"{member} is not set ({boundBy} sets it)";

    /// <summary>A member every start needs.</summary>
    public WiringCheck Required(string member, object? value, string boundBy)
    {
        _entries.Add(new Entry(member, boundBy, Required: true, IsSet: value is not null, AbsentWhen: null));
        return this;
    }

    /// <summary>A late reference every start needs.</summary>
    public WiringCheck Required<T>(Late<T> late) where T : class
    {
        _entries.Add(new Entry(late.Member, late.BoundBy, Required: true, IsSet: late.IsBound, AbsentWhen: null));
        return this;
    }

    /// <summary>A member that <paramref name="needed"/> says this start needs; otherwise it is optional, absent <paramref name="absentWhen"/>.</summary>
    public WiringCheck RequiredWhen(bool needed, string member, object? value, string boundBy, string absentWhen)
    {
        _entries.Add(new Entry(member, boundBy, Required: needed, IsSet: value is not null, AbsentWhen: needed ? null : absentWhen));
        return this;
    }

    /// <summary>A member no start needs: absent <paramref name="absentWhen"/>.</summary>
    public WiringCheck Optional(string member, object? value, string boundBy, string absentWhen) =>
        RequiredWhen(false, member, value, boundBy, absentWhen);

    /// <summary>A late reference no start needs at the check: absent <paramref name="absentWhen"/>.</summary>
    public WiringCheck Optional<T>(Late<T> late, string absentWhen) where T : class
    {
        _entries.Add(new Entry(late.Member, late.BoundBy, Required: false, IsSet: late.IsBound, AbsentWhen: absentWhen));
        return this;
    }

    /// <summary>Throws <see cref="CoreWiringException"/> naming every required member that is not set.</summary>
    public void Verify()
    {
        var missing = Missing;
        if (missing.Count > 0) throw new CoreWiringException(missing);
    }
}
