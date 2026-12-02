using SqlObserver.Infrastructure.PostgreSql;

namespace SqlObserver.UnitTests;

public sealed class ContainerRepositoryTransportTests
{
    [Theory]
    [InlineData("Host=database")]
    [InlineData("Host=database;SSL Mode=Disable")]
    [InlineData("Host=database;SSL Mode=Prefer")]
    [InlineData("Host=database;SSL Mode=Require")]
    [InlineData("Host=database;SSL Mode=VerifyCA")]
    public void StartupRejectsRepositoryConnectionsWithoutHostnameValidation(string connectionString)
    {
        Assert.Throws<InvalidOperationException>(() => PostgreSqlStartupSchema.RequireVerifiedTransport(connectionString));
    }

    [Fact]
    public void StartupAcceptsVerifiedRepositoryTransport()
    {
        PostgreSqlStartupSchema.RequireVerifiedTransport("Host=database;SSL Mode=VerifyFull");
    }
}
