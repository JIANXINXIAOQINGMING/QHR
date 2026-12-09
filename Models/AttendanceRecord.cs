namespace QHR.Models;

public sealed record AttendanceRecord
{
    public DateOnly Date { get; init; }
    // Local payroll choice for this account/date; QHR attendance sync is not its source.
    public bool HolidayUsesWeekendRate { get; init; }
    public DateTime? ClockIn { get; init; }
    public DateTime? ClockOut { get; init; }
    public IReadOnlyList<DateTime> CardTimes { get; init; } = Array.Empty<DateTime>();
    public double LeaveHours { get; init; }
    public IReadOnlyList<LeaveEntry> LeaveEntries { get; init; } = Array.Empty<LeaveEntry>();
    public double DelayedDeductionMinutes { get; init; }
    public IReadOnlyList<DelayedDeductionEntry> DelayedDeductions { get; init; } = [];
    public bool DelaySyncIncomplete { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public double UnverifiedDelayMinutes => Math.Max(0, DelayedDeductionMinutes - DelayedDeductions.Sum(item => item.Minutes)) +
        DelayedDeductions.Where(item => !item.HasRange).Sum(item => item.Minutes);
    public double QhrMealAllowanceCount { get; init; }
    public string ShiftName { get; init; } = string.Empty;
}

public sealed record DelayedDeductionEntry(string RecordId, DateTime? Start, DateTime? End, double Minutes)
{
    public bool TimeOnlyRange { get; init; }
    // v1.3.29 did not distinguish an outer form's time window from its detail rows.
    // Absent from older JSON on purpose: re-read those intervals before using them.
    public bool DetailReviewed { get; init; }
    // 旧缓存没有区分同一申请中的平级考勤汇总和抵扣明细。
    public bool PeerReviewed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRange => DetailReviewed && Start is DateTime start && End is DateTime end && end > start &&
        Minutes > 0 && Math.Abs((end - start).TotalMinutes - Minutes) <= 0.005;
}

public enum LeaveKind
{
    Unknown,
    Personal,
    Annual
}

public sealed class LeaveEntry
{
    public LeaveKind Kind { get; init; }
    public double Hours { get; init; }
    public string SourceTypeName { get; init; } = string.Empty;

    public string TypeText => Kind switch
    {
        LeaveKind.Personal => "事假",
        LeaveKind.Annual => "年假",
        _ => string.IsNullOrWhiteSpace(SourceTypeName) ? "请假" : SourceTypeName
    };
}
