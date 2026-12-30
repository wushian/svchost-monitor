namespace SvchostMonitor.Tests;

public class MonitorOptionsTests
{
    [Fact]
    public void ProtectedServices_are_trimmed_and_empty_entries_dropped()
    {
        var set = new MonitorOptions { ProtectedServices = " DcomLaunch , ,RPCSS,, LSM " }.ParseProtectedServices();

        Assert.Equal(["DcomLaunch", "LSM", "RPCSS"], set.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ProtectedServices_match_case_insensitively()
    {
        var set = new MonitorOptions { ProtectedServices = "DcomLaunch,DCOMLAUNCH" }.ParseProtectedServices();

        Assert.Single(set);
        Assert.Contains("dcomlaunch", set);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" , ,")]
    public void Blank_ProtectedServices_give_an_empty_set(string value) =>
        Assert.Empty(new MonitorOptions { ProtectedServices = value }.ParseProtectedServices());

    [Fact]
    public void Defaults_are_valid() =>
        Assert.Empty(MonitorOptions.GetValidationFailures(new MonitorOptions()));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Blank_ProcessName_is_rejected(string value) =>
        AssertOnlyFailure(new MonitorOptions { ProcessName = value }, "Monitor:ProcessName must not be empty");

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Bad_threshold_is_rejected(double value) =>
        AssertOnlyFailure(new MonitorOptions { MemThresholdGb = value },
            "Monitor:MemThresholdGb must be a finite number greater than 0");

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2_147_483, true)]
    [InlineData(2_147_484, false)]
    public void Interval_bounds(int value, bool valid) =>
        AssertBound(new MonitorOptions { CheckIntervalSeconds = value }, valid,
            "Monitor:CheckIntervalSeconds must be between 1 and 2147483");

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(525_600, true)]
    [InlineData(525_601, false)]
    public void Repeat_bounds(int value, bool valid) =>
        AssertBound(new MonitorOptions { RepeatAlertMinutes = value }, valid,
            "Monitor:RepeatAlertMinutes must be between 0 and 525600");

    [Fact]
    public void Validator_reports_every_failure_to_the_options_pipeline()
    {
        var validator = new MonitorOptionsValidator();

        Assert.True(validator.Validate(null, new MonitorOptions()).Succeeded);

        var result = validator.Validate(null, new MonitorOptions { ProcessName = "", CheckIntervalSeconds = 0 });
        Assert.True(result.Failed);
        Assert.Equal(2, result.Failures!.Count());
    }

    private static void AssertOnlyFailure(MonitorOptions options, string message) =>
        Assert.Equal([message], MonitorOptions.GetValidationFailures(options));

    private static void AssertBound(MonitorOptions options, bool valid, string message)
    {
        if (valid) Assert.Empty(MonitorOptions.GetValidationFailures(options));
        else       AssertOnlyFailure(options, message);
    }
}
