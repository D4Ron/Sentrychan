using System.Globalization;

namespace Sentrychan.Core.Models;

/// <summary>A quarter of the anime year. Winter starts on 1 January and belongs to the year it starts in.</summary>
public readonly record struct AnimeSeason(int Year, int Quarter) : IComparable<AnimeSeason>
{
    public static readonly string[] Names = ["Winter", "Spring", "Summer", "Fall"];

    public static AnimeSeason At(DateTime day) => new(day.Year, (day.Month - 1) / 3);

    public string Name => Names[Quarter];
    public string Title => $"{Name} {Year}";
    public AnimeSeason Next => Quarter == 3 ? new(Year + 1, 0) : new(Year, Quarter + 1);
    public AnimeSeason Previous => Quarter == 0 ? new(Year - 1, 3) : new(Year, Quarter - 1);
    public DateTime Start => new(Year, Quarter * 3 + 1, 1);
    /// <summary>The first day after it.</summary>
    public DateTime End => Start.AddMonths(3);

    /// <summary>"January to March", whatever language the computer speaks: the rest of the page is English.</summary>
    public string Months
    {
        get
        {
            var names = CultureInfo.InvariantCulture.DateTimeFormat;
            return $"{names.GetMonthName(Start.Month)} to {names.GetMonthName(Start.Month + 2)}";
        }
    }

    /// <summary>Where it stands on a day: on now and how far in, how long until it starts, or that it's over.</summary>
    public string When(DateTime today)
    {
        today = today.Date;
        if (today < Start)
        {
            var days = (Start - today).Days;
            return days == 1 ? "Starts tomorrow" : days <= 60 ? $"Starts in {days} days" : $"Starts in {Math.Round(days / 30.4)} months";
        }
        if (today >= End) return "Over";
        var left = (End - today).Days;
        return left <= 14 ? $"On now, {left} {(left == 1 ? "day" : "days")} left" : $"On now, week {(today - Start).Days / 7 + 1} of 13";
    }

    public int CompareTo(AnimeSeason other) => (Year, Quarter).CompareTo((other.Year, other.Quarter));
}
