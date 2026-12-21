using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Hubertech.Pulse.Api.Endpoints;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests;

public partial class SystemBackupEndpointTests
{
    [GeneratedRegex(@"^hubertech_pulse_\d{8}_\d{6}_\d{3}\.db$")]
    private static partial Regex BackupFileName();

    private static HttpRequestMessage BackupRequest(string? remoteIp)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/system/backup");
        if (remoteIp is not null)
        {
            request.Headers.Add(PulseApiFactory.RemoteIpHeader, remoteIp);
        }
        return request;
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task Loopback_caller_gets_a_valid_queryable_snapshot_in_the_backups_folder(string remoteIp)
    {
        await using var factory = new PulseApiFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
            db.AppSettings.Add(new AppSetting { Key = "backup.probe", Value = remoteIp, UpdatedUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var response = await factory.CreateClient().SendAsync(BackupRequest(remoteIp));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<BackupResponseDto>();
        Assert.NotNull(body);
        Assert.Equal(Path.Combine(factory.DatabaseDirectory, "backups"), Path.GetDirectoryName(body.BackupPath));
        Assert.Matches(BackupFileName(), Path.GetFileName(body.BackupPath));
        Assert.True(File.Exists(body.BackupPath));
        Assert.Equal(new FileInfo(body.BackupPath).Length, body.SizeBytes);
        Assert.True(body.SizeBytes > 0);
        Assert.Equal(TimeSpan.Zero, body.CreatedUtc.Offset);
        Assert.Contains(body.CreatedUtc.UtcDateTime.ToString("yyyyMMdd_HHmmss_fff"), body.BackupPath);

        await using var snapshot = new SqliteConnection($"Data Source={body.BackupPath};Mode=ReadOnly;Pooling=False");
        await snapshot.OpenAsync();
        await using (var integrity = snapshot.CreateCommand())
        {
            integrity.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", (string?)await integrity.ExecuteScalarAsync());
        }
        await using var query = snapshot.CreateCommand();
        query.CommandText = "SELECT Value FROM app_settings WHERE Key = 'backup.probe';";
        Assert.Equal(remoteIp, (string?)await query.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("203.0.113.9")]
    [InlineData("192.168.1.20")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("2001:4860:4860::8888")]
    public async Task Non_loopback_caller_is_forbidden_and_nothing_is_written(string remoteIp)
    {
        await using var factory = new PulseApiFactory();

        var response = await factory.CreateClient().SendAsync(BackupRequest(remoteIp));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(factory.DatabaseDirectory, "backups")));
    }

    [Fact]
    public async Task In_memory_database_returns_bad_request()
    {
        await using var factory = new PulseApiFactory { ConnectionString = "Data Source=:memory:" };

        var response = await factory.CreateClient().SendAsync(BackupRequest("127.0.0.1"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Get_does_not_create_a_backup()
    {
        await using var factory = new PulseApiFactory();

        var response = await factory.CreateClient().GetAsync("/api/system/backup");

        Assert.False(response.IsSuccessStatusCode);
        Assert.False(Directory.Exists(Path.Combine(factory.DatabaseDirectory, "backups")));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.10.20.30", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("10.0.0.1", false)]
    [InlineData("::ffff:192.168.0.1", false)]
    public void IsLoopbackCaller_unwraps_ipv4_mapped_addresses(string? address, bool expected) =>
        Assert.Equal(expected, SystemEndpoints.IsLoopbackCaller(address is null ? null : IPAddress.Parse(address)));
}
