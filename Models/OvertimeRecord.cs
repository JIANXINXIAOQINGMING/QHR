namespace QHR.Models;

public sealed class OvertimeRecord
{
    public DateOnly Date { get; init; }
    public string DateText => Date.ToString("yyyy-MM-dd");
    public string WeekText => Date.DayOfWeek switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日"
    };
    public string ClockInText { get; init; } = "--:--";
    public string ClockOutText { get; init; } = "--:--";
    public DayKind Kind { get; init; }
    public string KindText => Kind switch
    {
        DayKind.Holiday => "节假日",
        DayKind.Weekend => "周末",
        _ => "工作日"
    };
    public string HolidayName { get; init; } = string.Empty;
    public bool HolidayUsesWeekendRate { get; init; }
    public string DateTypeText => (string.IsNullOrWhiteSpace(HolidayName)
        ? KindText
        : $"{KindText} · {HolidayName}") + (HolidayUsesWeekendRate ? " · 按周末计费" : string.Empty);
    public decimal HourlyRate { get; init; }
    internal TimeSpan GrossDuration { get; init; }
    public double GrossHours => GrossDuration.TotalHours;
    public string GrossDurationText => FormatMinutes((int)GrossDuration.TotalMinutes);
    public decimal GrossOvertimePay { get; set; }
    public double UnverifiedDelayMinutes { get; init; }
    public bool DelaySyncIncomplete { get; init; }
    public bool HasUnverifiedDelay => DelaySyncIncomplete || UnverifiedDelayMinutes > 0.0001;
    internal TimeSpan DelayDuration { get; init; }
    public double DelayDeductedHours => DelayDuration.TotalHours;
    // 按扣前、扣后的完整分钟之差显示，避免单独舍入首末卡和抵扣中的秒数。
    public string DelayDeductedDurationText => FormatMinutes(
        (int)GrossDuration.TotalMinutes - (int)(GrossDuration - DelayDuration).TotalMinutes);
    public string DelayDetailText => UnverifiedDelayMinutes > 0
        ? $"{DelayDeductedDurationText}（另有 {FormatDuration(UnverifiedDelayMinutes / 60)} 的审批时段待核实，暂未扣减）"
        : DelaySyncIncomplete ? $"{DelayDeductedDurationText}（审批未核实）" : DelayDeductedDurationText;
    internal decimal ActualMinutes { get; init; }
    public double ActualHours => (double)(ActualMinutes / 60m);
    public string ActualDurationText => FormatDuration(ActualHours);
    public double LeaveHours { get; init; }
    public double UnclassifiedAbsenceHours { get; init; }
    public double PersonalLeaveHours { get; init; }
    public double AnnualLeaveHours { get; init; }
    public string LeaveSummaryText { get; init; } = string.Empty;
    internal decimal LeaveDeductedMinutes { get; set; }
    public double LeaveDeductedHours => (double)(LeaveDeductedMinutes / 60m);
    // 只用于按费率结算月度事假和封顶。日期页面始终使用 ActualHours / GrossOvertimePay。
    internal decimal SettlementMinutes => Math.Max(0, ActualMinutes - LeaveDeductedMinutes);
    internal double SettlementHours => (double)(SettlementMinutes / 60m);
    public decimal UncappedOvertimePay { get; set; }
    public decimal OvertimePay { get; set; }
    public decimal CapDeductedPay { get; set; }
    public double CapExcludedHours { get; set; }
    public string CapExcludedDurationText => FormatDuration(CapExcludedHours);
    public decimal MealAllowance { get; set; }
    public int MealAllowanceCount { get; init; }
    public decimal GrossAmount => GrossOvertimePay + MealAllowance;
    public decimal UncappedAmount => UncappedOvertimePay + MealAllowance;
    public decimal Amount { get; set; }
    public string SourceDescription { get; set; } = string.Empty;

    private static string FormatDuration(double hours) =>
        FormatMinutes((int)Math.Round(hours * 60d, MidpointRounding.AwayFromZero));

    internal static string FormatMinutes(int totalMinutes)
    {
        var sign = totalMinutes < 0 ? "-" : string.Empty;
        var absoluteMinutes = Math.Abs(totalMinutes);
        return $"{sign}{absoluteMinutes / 60}h{absoluteMinutes % 60:00}m";
    }
}
