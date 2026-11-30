using System.Globalization;
using System.Xml;

namespace Fleans.Domain.Activities;

public enum TimerType
{
    Duration,
    Date,
    Cycle
}

[GenerateSerializer]
public record TimerDefinition(
    [property: Id(0)] TimerType Type,
    [property: Id(1)] string Expression)
{
    public TimeSpan GetDueTime()
    {
        return Type switch
        {
            TimerType.Duration => XmlConvert.ToTimeSpan(Expression),
            TimerType.Date => GetDateDueTime(),
            TimerType.Cycle => ParseCycle().Interval,
            _ => throw new InvalidOperationException($"Unknown timer type: {Type}")
        };
    }

    private TimeSpan GetDateDueTime()
    {
        var targetDate = DateTimeOffset.Parse(Expression, CultureInfo.InvariantCulture);
        var remaining = targetDate - DateTimeOffset.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public TimerDefinition? DecrementCycle()
    {
        if (Type != TimerType.Cycle)
            throw new InvalidOperationException("DecrementCycle can only be called on Cycle timers");

        var (repeatCount, _) = ParseCycle();

        // Infinite repetition (R/PT...)
        if (repeatCount == null)
            return this;

        // Last repetition
        if (repeatCount <= 1)
            return null;

        var parts = Expression.Split('/');
        return new TimerDefinition(TimerType.Cycle, $"R{repeatCount - 1}/{parts[1]}");
    }

    /// <summary>
    /// The zero-count cycle a bounded cycle leaves behind once its last repetition fired, so a
    /// late tick finds it spent rather than untracked and starting over (#1136).
    /// </summary>
    public TimerDefinition ToExhaustedCycle()
        => new(TimerType.Cycle, $"R0/{Expression.Split('/')[1]}");

    /// <summary>True for the marker <see cref="ToExhaustedCycle"/> returns.</summary>
    public bool IsExhaustedCycle()
        => Type == TimerType.Cycle && ParseCycle().RepeatCount == 0;

    public (int? RepeatCount, TimeSpan Interval) ParseCycle()
    {
        var parts = Expression.Split('/');
        if (parts.Length != 2)
            throw new InvalidOperationException($"Invalid cycle expression: {Expression}. Expected format: R{{count}}/{{duration}}");

        var repeatPart = parts[0];
        int? repeatCount = repeatPart.Length > 1
            ? int.Parse(repeatPart[1..], CultureInfo.InvariantCulture)
            : null;

        var interval = XmlConvert.ToTimeSpan(parts[1]);
        return (repeatCount, interval);
    }
}
