using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Testcontainers.PostgreSql;

namespace Tamma.Api.Tests.GitHub;

/// <summary>An install link counts once, also when two people come back from GitHub at the same moment.</summary>
[TestFixture]
[Category("Integration")]
public class UsedInstallStatePostgresTests
{
    private PostgreSqlContainer _postgres = null!;
    private DbContextOptions<ControlPlaneDbContext> _options = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _postgres = new PostgreSqlBuilder().WithImage("postgres:16-alpine").WithDatabase("tamma_cp_install_state_test")
            .WithUsername("postgres").WithPassword("postgres").Build();
        await _postgres.StartAsync();
        var builder = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseNpgsql(
            _postgres.GetConnectionString(), npgsql => npgsql.MigrationsHistoryTable("__ControlPlaneMigrationsHistory"));
        ControlPlaneDbContext.ConfigureControlPlaneWarnings(builder);
        _options = builder.Options;
        await using var db = new ControlPlaneDbContext(_options);
        await db.Database.MigrateAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _postgres.DisposeAsync();

    private async Task<bool> UseAsync(string nonce)
    {
        await using var db = new ControlPlaneDbContext(_options);
        return await new InstallationRepository(db).UseInstallStateAsync(nonce, DateTime.UtcNow.AddMinutes(10));
    }

    private async Task AddExpiredAsync(int count)
    {
        await using var db = new ControlPlaneDbContext(_options);
        db.UsedInstallStates.AddRange(Enumerable.Range(0, count).Select(_ =>
            new UsedInstallState { Nonce = Guid.NewGuid().ToString("N"), ExpiresAt = DateTime.UtcNow.AddMinutes(-1) }));
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task Different_links_at_the_same_time_are_all_accepted()
    {
        for (var round = 0; round < 20; round++)
        {
            await AddExpiredAsync(20);
            (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => UseAsync(Guid.NewGuid().ToString("N"))))).Should().OnlyContain(used => used);
        }

        await using var db = new ControlPlaneDbContext(_options);
        (await db.UsedInstallStates.CountAsync(s => s.ExpiresAt < DateTime.UtcNow)).Should().Be(0);
    }

    [Test]
    public async Task The_same_link_at_the_same_time_is_accepted_once()
    {
        for (var round = 0; round < 20; round++)
        {
            var nonce = Guid.NewGuid().ToString("N");
            (await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => UseAsync(nonce)))).Count(used => used).Should().Be(1);
            (await UseAsync(nonce)).Should().BeFalse();
        }
    }

    [Test]
    public async Task Another_database_error_is_an_error()
    {
        var tooLong = new string('x', 10_000);
        await FluentActions.Awaiting(() => UseAsync(tooLong)).Should().ThrowAsync<Exception>();
    }
}
