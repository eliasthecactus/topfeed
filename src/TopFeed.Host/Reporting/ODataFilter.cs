using Microsoft.OData.UriParser;

namespace TopFeed.Host.Reporting;

/// <summary>
/// $filter and $orderby on rows in memory. The library checks and parses the expression; here it becomes a function of
/// the row. Null follows the standard: comparing with it gives null, except "eq null" and "ne null", and a row is only
/// kept when the filter is true. What is not supported throws <see cref="NotSupportedException"/>, so the client gets an
/// error and never a wrong result.
/// </summary>
public static class ODataFilter
{
    public static Func<object?[], bool> Compile(FilterClause clause, IReadOnlyDictionary<string, int> columns)
    {
        var value = Value(clause.Expression, columns);
        return row => value(row) is true;
    }

    public static Func<object?[], object?> Value(SingleValueNode node, IReadOnlyDictionary<string, int> columns)
    {
        switch (node)
        {
            case ConstantNode c:
                var constant = Normal(c.Value);
                return _ => constant;
            case ConvertNode c:
                return Value(c.Source, columns);
            case SingleValuePropertyAccessNode { Source: ResourceRangeVariableReferenceNode } p:
                var at = columns[p.Property.Name];
                return row => Normal(row[at]);
            case UnaryOperatorNode { OperatorKind: UnaryOperatorKind.Not } u:
                var operand = Value(u.Operand, columns);
                return row => operand(row) is bool b ? !b : null;
            case UnaryOperatorNode { OperatorKind: UnaryOperatorKind.Negate } u:
                var number = Value(u.Operand, columns);
                return row => number(row) switch { long l => -l, double d => -d, _ => null };
            case BinaryOperatorNode b:
                return Binary(b.OperatorKind, Value(b.Left, columns), Value(b.Right, columns));
            case InNode { Right: CollectionConstantNode list } i:
                var left = Value(i.Left, columns);
                var values = list.Items.Select(x => Normal(x is ConstantNode c ? c.Value : throw Unsupported("in"))).ToList();
                return row => left(row) is var v && values.Any(x => Equal(v, x));
            case SingleValueFunctionCallNode f:
                return Function(f.Name, f.Parameters.Select(p => Value(p as SingleValueNode ?? throw Unsupported(f.Name), columns)).ToArray());
            default:
                throw Unsupported(node.Kind.ToString());
        }
    }

    /// <summary>Order of $orderby: empty values first, text byte by byte.</summary>
    public static int Compare(object? a, object? b)
    {
        a = Normal(a); b = Normal(b);
        if (a is null || b is null) return (a is null ? 0 : 1) - (b is null ? 0 : 1);
        return Order(a, b) ?? 0;
    }

    private static Func<object?[], object?> Binary(BinaryOperatorKind kind, Func<object?[], object?> left, Func<object?[], object?> right) => kind switch
    {
        BinaryOperatorKind.And => row => left(row) switch
        {
            false => false,
            true => right(row) as bool?,
            _ => right(row) is false ? false : null,
        },
        BinaryOperatorKind.Or => row => left(row) switch
        {
            true => true,
            false => right(row) as bool?,
            _ => right(row) is true ? true : null,
        },
        BinaryOperatorKind.Equal => row => Equal(left(row), right(row)),
        BinaryOperatorKind.NotEqual => row => !Equal(left(row), right(row)),
        BinaryOperatorKind.GreaterThan => row => Order(left(row), right(row)) is { } c ? c > 0 : null,
        BinaryOperatorKind.GreaterThanOrEqual => row => Order(left(row), right(row)) is { } c ? c >= 0 : null,
        BinaryOperatorKind.LessThan => row => Order(left(row), right(row)) is { } c ? c < 0 : null,
        BinaryOperatorKind.LessThanOrEqual => row => Order(left(row), right(row)) is { } c ? c <= 0 : null,
        _ => throw Unsupported(kind.ToString()),
    };

    private static Func<object?[], object?> Function(string name, Func<object?[], object?>[] args)
    {
        return (name, args.Length) switch
        {
            ("contains", 2) => Texts((a, b) => a.Contains(b, StringComparison.Ordinal)),
            ("startswith", 2) => Texts((a, b) => a.StartsWith(b, StringComparison.Ordinal)),
            ("endswith", 2) => Texts((a, b) => a.EndsWith(b, StringComparison.Ordinal)),
            ("indexof", 2) => Texts((a, b) => (long)a.IndexOf(b, StringComparison.Ordinal)),
            ("concat", 2) => Texts((a, b) => a + b),
            ("tolower", 1) => Text(a => a.ToLowerInvariant()),
            ("toupper", 1) => Text(a => a.ToUpperInvariant()),
            ("trim", 1) => Text(a => a.Trim()),
            ("length", 1) => Text(a => (long)a.Length),
            ("year", 1) => Time(t => t.Year), ("month", 1) => Time(t => t.Month), ("day", 1) => Time(t => t.Day),
            ("hour", 1) => Time(t => t.Hour), ("minute", 1) => Time(t => t.Minute), ("second", 1) => Time(t => t.Second),
            ("date", 1) => row => args[0](row) switch { DateTimeOffset t => DateOnly.FromDateTime(t.DateTime), DateOnly d => d, _ => null },
            ("now", 0) => _ => DateTimeOffset.UtcNow,
            _ => throw Unsupported(name),
        };

        Func<object?[], object?> Text(Func<string, object> f) => row => args[0](row) is string a ? f(a) : null;
        Func<object?[], object?> Texts(Func<string, string, object> f) => row => args[0](row) is string a && args[1](row) is string b ? f(a, b) : null;
        Func<object?[], object?> Time(Func<DateTime, int> f) => row => args[0](row) switch
        {
            DateTimeOffset t => (long)f(t.DateTime),
            DateOnly d => (long)f(d.ToDateTime(TimeOnly.MinValue)),
            _ => null,
        };
    }

    private static bool Equal(object? a, object? b) => a is null || b is null ? a is null && b is null : Order(a, b) == 0;

    private static int? Order(object? a, object? b) => (a, b) switch
    {
        (null, _) or (_, null) => null,
        (string x, string y) => string.CompareOrdinal(x, y),
        (long x, long y) => x.CompareTo(y),
        (long or double, long or double) => Convert.ToDouble(a).CompareTo(Convert.ToDouble(b)),
        (bool x, bool y) => x.CompareTo(y),
        (DateTimeOffset x, DateTimeOffset y) => x.CompareTo(y),
        (DateOnly x, DateOnly y) => x.CompareTo(y),
        // A day against a point in time: the start of that day here.
        (DateOnly x, DateTimeOffset y) => new DateTimeOffset(x.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local)).CompareTo(y),
        (DateTimeOffset x, DateOnly y) => x.CompareTo(new DateTimeOffset(y.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local))),
        _ => throw Unsupported($"comparing {a!.GetType().Name} with {b!.GetType().Name}"),
    };

    /// <summary>All numbers as long or double, so that 5, 5.0 and 5.0m are the same.</summary>
    private static object? Normal(object? v) => v switch
    {
        null or string or long or double or bool or DateTimeOffset or DateOnly => v,
        sbyte or byte or short or int => Convert.ToInt64(v),
        float or decimal => Convert.ToDouble(v),
        _ => throw Unsupported(v.GetType().Name),
    };

    private static NotSupportedException Unsupported(string what) => new($"\"{what}\" is not supported in a query of this feed.");
}
