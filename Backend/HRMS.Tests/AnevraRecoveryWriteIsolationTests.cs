public sealed class AnevraRecoveryWriteIsolationTests
{
    [Fact]
    public void RequiresTheDedicatedLoginWithNoPooling()
    {
        AnevraRecoveryWriteIsolation.ValidateConnection("User ID=anevra_cutover_migrator;Pooling=false");
    }

    [Theory]
    [InlineData("User ID=root;Pooling=false")]
    [InlineData("User ID=anevra_recovery_readonly;Pooling=false")]
    [InlineData("User ID=anevra_cutover_emergency;Pooling=false")]
    [InlineData("User ID=anevra_cutover_migrator")]
    [InlineData("User ID=anevra_cutover_migrator;Pooling=true")]
    public void RejectsOtherUsersOrPooling(string connectionString)
    {
        Assert.Throws<InvalidOperationException>(() => AnevraRecoveryWriteIsolation.ValidateConnection(connectionString));
    }

    [Fact]
    public async Task RequestedPreflightRejectsMissingRehearsalBeforeOpeningTheTarget()
    {
        Assert.Equal(2, await MigrationHost.RunAsync(["validate", "--verify-anevra-write-isolation"]));
    }
}
