using Cronos;
using MyBackup.Core.Jobs;

namespace MyBackup.Core.Tests;

public class ScheduleStateTests
{
    private static readonly CronExpression Nightly = CronExpression.Parse("0 1 * * *");
    private static DateTimeOffset At(int day, int hour, int minute = 0, int second = 0) => new(2026, 12, day, hour, minute, second, TimeSpan.Zero);

    private static DateTimeOffset? Missed(DateTimeOffset? reference, DateTimeOffset now) =>
        ScheduleState.FindMissed(Nightly, reference, now, TimeZoneInfo.Utc);

    [Fact]
    public void ServiceStartedAfterNightRunMissedIt()
    {
        // Как на сервере: последний запуск 01.12 в 01:00, служба поднялась 02.12 в 04:35 — запуск 02.12 01:00 пропущен.
        Assert.Equal(At(2, 1), Missed(At(1, 1), At(2, 4, 35)));
    }

    [Fact]
    public void NothingMissed()
    {
        Assert.Null(Missed(At(2, 1, 0, 5), At(2, 8, 52))); // ночной запуск был
        Assert.Null(Missed(At(1, 15), At(2, 0, 59))); // до запуска ещё минута
        Assert.Null(Missed(null, At(2, 4, 35))); // первый старт службы — догонять нечего
        Assert.Null(Missed(At(3, 1), At(2, 4, 35))); // часы перевели назад
    }

    [Fact]
    public void SeveralMissedRunsGiveOneCatchUp()
    {
        // Сервер был выключен три ночи — догоняем один раз, последний пропущенный.
        Assert.Equal(At(2, 1), Missed(At(1, 0), At(2, 4, 35)));
        Assert.Equal(At(2, 1), Missed(new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero), At(2, 4, 35)));
    }

    [Fact]
    public void StateSurvivesRestartAndBadFile()
    {
        var file = Path.Combine(Path.GetTempPath(), "mybackup-sched-" + Guid.NewGuid().ToString("N"), "schedule-state.json");
        try
        {
            new ScheduleState(file).SetHandled("nightly", At(2, 1));
            var reloaded = new ScheduleState(file);
            Assert.Equal(At(2, 1), reloaded.HandledUntil("NIGHTLY"));
            Assert.Null(reloaded.HandledUntil("other"));

            File.WriteAllText(file, "{ испорчен");
            var broken = new ScheduleState(file);
            Assert.Null(broken.HandledUntil("nightly")); // без исключения
            broken.SetHandled("nightly", At(3, 1));
            Assert.Equal(At(3, 1), new ScheduleState(file).HandledUntil("nightly"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, true);
        }
    }
}
