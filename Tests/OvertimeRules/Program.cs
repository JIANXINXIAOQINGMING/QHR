using QHR.Models;
using QHR.Services;

// dotnet run --project Tests/OvertimeRules   (pure calculation, no user data or network)
var monday = new DateTime(2026, 8, 3);
var saturday = monday.AddDays(5);
var calculator = new OvertimeCalculator();
IReadOnlyList<OvertimeRecord> Calculate(AppSettings settings, params AttendanceRecord[] days) =>
    calculator.Calculate(days, new Dictionary<DateOnly, HolidayInfo>(), settings);
AttendanceRecord Day(DateTime date, double start, double end, params (double From, double To)[] delays) => new()
{
    Date = DateOnly.FromDateTime(date), ClockIn = date.AddHours(start), ClockOut = date.AddHours(end),
    DelayedDeductions = delays.Select((range, i) => new DelayedDeductionEntry(i.ToString(),
        date.AddHours(range.From), date.AddHours(range.To), (range.To - range.From) * 60) { DetailReviewed = true }).ToArray()
};
AttendanceRecord Leave(DateTime date, double personal, double annual = 0, double unknown = 0) => new()
{
    Date = DateOnly.FromDateTime(date),
    LeaveHours = personal + annual + unknown,
    LeaveEntries = [new() { Kind = LeaveKind.Personal, Hours = personal }, new() { Kind = LeaveKind.Annual, Hours = annual }]
};
static void Check(string label, bool ok)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine($"PASS {label}");
}

var overlap = Calculate(new(), Day(monday, 9, 23, (12, 13), (18.5, 19.5), (19.25, 20), (19.25, 20), (23, 24))).Single();
Check("Clip to overtime, union overlapping and duplicate requests, ignore touching/outside",
    overlap.GrossHours == 4 && overlap.DelayDeductedHours == 1 && overlap.ActualHours == 3 && overlap.GrossOvertimePay == 60);
var late = Calculate(new(), Day(monday, 20, 22, (19, 20))).Single();
Check("No overtime or deduction before first punch", late.ActualHours == 2 && late.DelayDeductedHours == 0);
var night = Calculate(new(), Day(saturday, 21, 26, (20, 21.5), (23.5, 24.5), (25.5, 27))).Single();
Check("Overnight shift clipped at both ends, meal threshold uses retained time",
    night.ActualHours == 3 && night.GrossOvertimePay == 90 && night.MealAllowanceCount == 0);
var rounded = Calculate(new() { RoundingMinutes = 30 }, Day(saturday, 9, 13.25, (10, 10.25))).Single();
Check("Deduct before rounding", rounded.ActualHours == 4 && rounded.MealAllowanceCount == 1);
var below = Calculate(new() { MinimumOvertimeHours = 1 }, Day(monday, 9, 20, (19, 19.5))).Single();
Check("Minimum applies after deduction", below.ActualHours == 0 && below.GrossOvertimePay == 0);
var pending = Calculate(new(), new AttendanceRecord { Date = DateOnly.FromDateTime(saturday),
    ClockIn = saturday.AddHours(9), ClockOut = saturday.AddHours(13), DelayedDeductionMinutes = 60 }).Single();
Check("Old minute-only data is flagged and not blindly deducted",
    pending.ActualHours == 4 && pending.UnverifiedDelayMinutes == 60 && pending.DelayDetailText.Contains("暂未扣减"));

var workingDay = Day(monday, 9, 23, (20, 21));   // 3h × 20
var weekend = Day(saturday, 9, 13);               // 4h × 30
var leave = Leave(monday.AddDays(1), 4, 2, 1);
var records = Calculate(new(), workingDay, weekend, leave);
var month = OvertimeCalculator.BuildMonthlySummary(records).Single();
Check("Leave changes neither the daily hours, pay nor meal entitlement",
    records[0].ActualHours == 3 && records[0].GrossOvertimePay == 60 && records[0].MealAllowance == 20 &&
    records[1].ActualHours == 0 && records[1].GrossOvertimePay == 0 &&
    records[2].ActualHours == 4 && records[2].GrossOvertimePay == 120 && records[2].MealAllowance == 20);
Check("Monthly settlement deducts only personal leave across rates",
    month.TotalHours == 7 && month.LeaveHours == 6 && month.UnclassifiedAbsenceHours == 1 && month.PersonalLeaveHours == 4 && month.LeaveDeductedHours == 4 &&
    month.GrossOvertimePay == 180 && month.LeaveDeductedPay == 90 && month.OvertimePay == 90 && month.TotalAmount == 130);
var disabled = OvertimeCalculator.BuildMonthlySummary(Calculate(new() { DeductLeaveFromOvertime = false }, leave, weekend)).Single();
Check("Disabling settlement keeps leave records, pays full overtime", disabled.PersonalLeaveHours == 4 &&
    disabled.LeaveDeductedHours == 0 && disabled.LeaveDeductedPay == 0 && disabled.OvertimePay == 120);
var capped = OvertimeCalculator.BuildMonthlySummary(Calculate(new() { EnableOvertimePayCap = true, MonthlyOvertimePayCap = 70 },
    workingDay, leave, weekend)).Single();
Check("Cap is separate, applied after leave, and excludes meals", capped.LeaveDeductedPay == 90 &&
    capped.CapDeductedPay == 20 && capped.OvertimePay == 70 && capped.MealAllowance == 40);
var months = OvertimeCalculator.BuildMonthlySummary(Calculate(new(), workingDay, Leave(monday.AddDays(1), 8),
    Day(new DateTime(2026, 9, 1), 9, 21)));
Check("Excess leave neither produces negative hours nor carries to next month", months.Count == 2 &&
    months[1].LeaveDeductedHours == 3 && months[1].PersonalLeaveHours == 8 && months[1].OvertimePay == 0 &&
    months[0].LeaveDeductedHours == 0 && months[0].OvertimePay == 40);

OvertimeRecord Overnight(bool clocksOnly) => Calculate(new(), new AttendanceRecord {
    Date = DateOnly.FromDateTime(saturday), ClockIn = saturday.AddHours(21), ClockOut = saturday.AddHours(26),
    DelayedDeductions = [new("night", saturday.AddMinutes(30), saturday.AddMinutes(90), 60) { TimeOnlyRange = clocksOnly, DetailReviewed = true }]
}).Single();
Check("Time-only post-midnight interval belongs to overnight shift", Overnight(true).GrossOvertimePay == 120 && Overnight(true).ActualHours == 4);
Check("Do not move explicitly dated times to another day", Overnight(false).GrossOvertimePay == 150);
Check("Provisional income cannot confirm a goal in the affected settlement month",
    OvertimeCalculator.HasUnverifiedSettlement([pending, records[0]], [records[0]]) &&
    !OvertimeCalculator.HasUnverifiedSettlement([records[0]], [records[0]]) &&
    !OvertimeCalculator.HasUnverifiedSettlement([pending], [new() { Date = new(2026, 9, 1) }]));
var absence = OvertimeCalculator.BuildMonthlySummary(Calculate(new(), Leave(monday, 0, 0, 8))).Single();
Check("Unknown absence is not reported as approved leave", absence.LeaveHours == 0 && absence.UnclassifiedAbsenceHours == 8 && absence.LeaveDeductedPay == 0);

foreach (var (date, start, end, expectedMinutes, meals) in new[]
{
    ("2026-11-03", "09:22", "21:45", 45, 0), ("2026-11-04", "09:19", "21:57", 57, 0),
    ("2026-11-24", "09:16", "22:58", 118, 1), ("2026-11-24", "09:16", "23:00", 120, 1),
    ("2026-11-24", "09:16", "21:59", 59, 0), ("2026-11-24", "09:16", "22:00", 60, 1),
    ("2026-11-24", "09:16", "21:59:50", 59, 0), ("2026-11-28", "15:00:05", "21:00", 240, 1),
    ("2026-11-28", "11:56:40", "21:20", 444, 1), ("2026-11-28", "15:01", "21:00", 239, 0),
    ("2026-11-28", "15:00", "21:00", 240, 1)
})
{
    var day = DateOnly.Parse(date);
    var record = Calculate(new(), new AttendanceRecord { Date = day, ClockIn = day.ToDateTime(TimeOnly.Parse(start)),
        ClockOut = day.ToDateTime(TimeOnly.Parse(end)), DelayedDeductions = [
            new("row", day.ToDateTime(new(19, 0)), day.ToDateTime(new(21, 0)), 120) { DetailReviewed = true }] }).Single();
    Check($"{date} {start}-{end}: retains {expectedMinutes} minutes and {meals} meals",
        record.DelayDeductedHours == 2 && Math.Round(record.ActualHours * 60) == expectedMinutes &&
        record.GrossDurationText == $"{expectedMinutes / 60 + 2}h{expectedMinutes % 60:00}m" &&
        record.DelayDeductedDurationText == "2h00m" && record.ActualDurationText == $"{expectedMinutes / 60}h{expectedMinutes % 60:00}m" &&
        record.GrossOvertimePay > 0 && record.MealAllowanceCount == meals);
}

var clippedSeconds = Calculate(new(), new AttendanceRecord
{
    Date = DateOnly.FromDateTime(saturday),
    ClockIn = saturday.AddHours(15).AddSeconds(5), ClockOut = saturday.AddHours(21),
    DelayedDeductions = [new("clipped", saturday.AddHours(15), saturday.AddHours(17), 120) { DetailReviewed = true }]
}).Single();
Check("Truncate punches before clipping approved intervals and checking the meal threshold",
    clippedSeconds.GrossDurationText == "6h00m" && clippedSeconds.DelayDeductedDurationText == "2h00m" &&
    clippedSeconds.ActualDurationText == "4h00m" && clippedSeconds.MealAllowanceCount == 1 &&
    clippedSeconds.SourceDescription.Contains("2h00m"));

var weekendPunches = new AttendanceRecord
{
    Date = DateOnly.FromDateTime(saturday),
    ClockIn = saturday.Add(new TimeSpan(10, 9, 45)), ClockOut = saturday.Add(new TimeSpan(11, 7, 5))
};
var weekendPay = Calculate(new(), weekendPunches).Single();
Check("10:09:45 to 11:07:05 pays 58 weekend minutes without changing raw punches",
    weekendPay.ActualDurationText == "0h58m" && weekendPay.GrossOvertimePay == 29m &&
    weekendPay.OvertimePay == 29m && weekendPay.MealAllowanceCount == 0 &&
    weekendPunches.ClockIn?.Second == 45 && weekendPunches.ClockOut?.Second == 5);
var latePunches = Calculate(new(), new AttendanceRecord
{
    Date = DateOnly.FromDateTime(monday),
    ClockIn = monday.AddHours(20).AddSeconds(59).AddMilliseconds(999), ClockOut = monday.AddHours(21)
}).Single();
Check("A late workday start also ignores seconds and sub-second ticks",
    latePunches.ActualDurationText == "1h00m" && latePunches.OvertimePay == 20m && latePunches.MealAllowanceCount == 1);
var midnightPunches = Calculate(new(), new AttendanceRecord
{
    Date = DateOnly.FromDateTime(saturday),
    ClockIn = saturday.AddDays(1).AddSeconds(-1), ClockOut = saturday.AddDays(1).AddSeconds(1)
}).Single();
Check("Truncating overnight punches preserves their dates", midnightPunches.ActualDurationText == "0h01m");

AttendanceRecord Minutes(DateTime date, int minutes) => new()
{
    Date = DateOnly.FromDateTime(date), ClockIn = date.AddHours(9), ClockOut = date.AddHours(19).AddMinutes(minutes)
};
var rate = new AppSettings { WorkdayRate = 20.10m };
foreach (var paid in new[] { Calculate(rate, Minutes(monday, 5)),
                             Calculate(rate, Minutes(monday, 1), Minutes(monday.AddDays(1), 4)) })
{
    var monthly = OvertimeCalculator.BuildMonthlySummary(paid).Single();
    Check($"Five minutes at 20.10/h in {paid.Count} days rounds from 1.675 to 1.68",
        monthly.GrossOvertimePay == 1.68m && monthly.OvertimePay == 1.68m &&
        OvertimeCalculator.CalculateGrossOvertimePay(paid) == 1.68m);
}
var afterLeave = OvertimeCalculator.BuildMonthlySummary(Calculate(rate, Minutes(monday, 1),
    Minutes(monday.AddDays(1), 64), Leave(monday.AddDays(2), 1))).Single();
Check("Deducting leave across dates keeps five paid minutes precise",
    afterLeave.GrossOvertimePay == 21.78m && afterLeave.LeaveDeductedPay == 20.10m && afterLeave.OvertimePay == 1.68m);

var oct1 = new DateOnly(2026, 10, 1);
var oct2 = oct1.AddDays(1);
var makeupSunday = oct1.AddDays(3);
var nationalDayCalendar = new[] { oct1, oct2, makeupSunday }.ToDictionary(d => d,
    d => new HolidayInfo { Date = d, Name = "国庆节", IsOffDay = d != makeupSunday });
AttendanceRecord HolidayShift(DateOnly date, bool weekendRate = false) => new()
{
    Date = date, ClockIn = date.ToDateTime(new TimeOnly(16, 0)), ClockOut = date.ToDateTime(new TimeOnly(20, 0)),
    HolidayUsesWeekendRate = weekendRate
};
var holidayRates = new AppSettings { HolidayRate = 67.5m, WeekendRate = 32.5m,
    EnableOvertimePayCap = true, MonthlyOvertimePayCap = 10, ExcludeHolidayPayFromCap = true };
var mixedHolidays = calculator.Calculate([HolidayShift(oct1), HolidayShift(oct2, true)], nationalDayCalendar, holidayRates);
var holidaySummary = OvertimeCalculator.BuildMonthlySummary(mixedHolidays).Single();
Check("Custom weekend rate applies only on selected statutory holiday, retaining four holiday hours and meal per date",
    mixedHolidays[0].HourlyRate == 67.5m && mixedHolidays[0].OvertimePay == 270m && !mixedHolidays[0].HolidayUsesWeekendRate &&
    mixedHolidays[1].HourlyRate == 32.5m && mixedHolidays[1].GrossOvertimePay == 130m && mixedHolidays[1].OvertimePay == 130m &&
    mixedHolidays[1].DateTypeText.Contains("按周末计费") && holidaySummary.HolidayHours == 8 && holidaySummary.WeekendHours == 0 &&
    holidaySummary.MealAllowanceCount == 2 && holidaySummary.CapDeductedPay == 0 && holidaySummary.TotalAmount == 440m &&
    OvertimeCalculator.CalculateGrossOvertimePay(mixedHolidays) == 400m);
var restoredHoliday = calculator.Calculate([HolidayShift(oct2)], nationalDayCalendar, holidayRates).Single();
Check("Returning to holiday rate restores normal holiday pay and date label",
    restoredHoliday.OvertimePay == 270m && !restoredHoliday.DateTypeText.Contains("按周末计费"));
var makeup = calculator.Calculate([HolidayShift(makeupSunday, true)], nationalDayCalendar, holidayRates).Single();
Check("A saved override cannot turn a makeup workday into a holiday or change its hourly rate",
    makeup.Kind == DayKind.Workday && !makeup.HolidayUsesWeekendRate && makeup.ActualHours == 1 &&
    makeup.GrossOvertimePay == 20m && makeup.OvertimePay == 10m);
var leaveOnHoliday = calculator.Calculate([HolidayShift(oct2, true), HolidayShift(oct1.AddDays(9)),
    Leave(oct1.AddDays(11).ToDateTime(TimeOnly.MinValue), 5)], nationalDayCalendar, holidayRates);
Check("Leave settles weekend first, then debits the holiday at its selected hourly rate",
    leaveOnHoliday[0].LeaveDeductedHours == 1 && leaveOnHoliday[0].OvertimePay == 97.5m &&
    leaveOnHoliday[1].LeaveDeductedHours == 4);
