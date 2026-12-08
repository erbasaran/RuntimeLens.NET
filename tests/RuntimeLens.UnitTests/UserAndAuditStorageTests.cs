using AwesomeAssertions;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Options;
using RuntimeLens.Security;
using RuntimeLens.Storage;
using RuntimeLens.Storage.SQLite;
using Xunit;

namespace RuntimeLens.UnitTests;

public class UserAndAuditStorageTests
{
    [Fact]
    public void PasswordHasher_ShouldProduceUniqueSaltedHashesAndVerifyCorrectly()
    {
        var (hash1, salt1) = PasswordHasher.HashPassword("S3cur3!Pass#2026");
        var (hash2, salt2) = PasswordHasher.HashPassword("S3cur3!Pass#2026");

        hash1.Should().NotBeNullOrWhiteSpace();
        salt1.Should().NotBeNullOrWhiteSpace();
        salt1.Should().NotBe(salt2);
        hash1.Should().NotBe(hash2);

        PasswordHasher.VerifyPassword("S3cur3!Pass#2026", hash1, salt1).Should().BeTrue();
        PasswordHasher.VerifyPassword("S3cur3!Pass#2026", hash2, salt2).Should().BeTrue();
        PasswordHasher.VerifyPassword("WrongPassword!", hash1, salt1).Should().BeFalse();
        PasswordHasher.VerifyPassword(string.Empty, hash1, salt1).Should().BeFalse();
        PasswordHasher.VerifyPassword("S3cur3!Pass#2026", "not-base64!!!", salt1).Should().BeFalse();
    }

    [Fact]
    public void InMemoryStorageProvider_ShouldNotImplementPersistentUserStore()
    {
        IRuntimeLensStore inMemory = new InMemoryStorageProvider(new StorageOptions(), new RetentionOptions());
        (inMemory is IRuntimeLensUserStore).Should().BeFalse();
    }

    [Fact]
    public async Task SqliteStorageProvider_ShouldPersistUsersAndAuditLogsAcrossRestart_AndProtectRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "rl_users_sqlite_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "runtimelens.db");

        try
        {
            var (rootHash, rootSalt) = PasswordHasher.HashPassword("RootPass123!");
            var (viewerHash, viewerSalt) = PasswordHasher.HashPassword("ViewerPass123!");

            using (var sqlite = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath }))
            {
                await sqlite.SaveUserAsync(new DashboardUser
                {
                    Id = "usr_root",
                    Username = "rootadmin",
                    DisplayName = "Root Administrator",
                    PasswordHash = rootHash,
                    PasswordSalt = rootSalt,
                    Role = DashboardUserRole.Admin,
                    IsRoot = true,
                    IsActive = true
                }, ct);

                await sqlite.SaveUserAsync(new DashboardUser
                {
                    Id = "usr_viewer",
                    Username = "alice",
                    DisplayName = "Alice Viewer",
                    PasswordHash = viewerHash,
                    PasswordSalt = viewerSalt,
                    Role = DashboardUserRole.Viewer,
                    IsRoot = false,
                    IsActive = true
                }, ct);

                await sqlite.StoreAuditEntryAsync(new DashboardAuditEntry
                {
                    Username = "rootadmin",
                    Role = "Admin",
                    Action = "UserCreated",
                    Target = "alice",
                    Details = "Role=Viewer",
                    IpAddress = "127.0.0.1",
                    Success = true
                }, ct);

                // Telemetry clear MUST preserve persistent users and audit trail
                await sqlite.ClearAsync(ct);
            }

            // Re-open SQLite storage to prove durable persistence across restarts
            using (var reopened = new SqliteStorageProvider(new SqliteStorageOptions { FilePath = dbPath }))
            {
                var users = await reopened.GetUsersAsync(ct);
                users.Should().HaveCount(2);

                var root = await reopened.GetUserByUsernameAsync("ROOTADMIN", ct);
                root.Should().NotBeNull();
                root!.IsRoot.Should().BeTrue();
                PasswordHasher.VerifyPassword("RootPass123!", root.PasswordHash, root.PasswordSalt).Should().BeTrue();

                // Root account MUST NEVER be deleted at storage layer
                var deletedRoot = await reopened.DeleteUserAsync("usr_root", ct);
                deletedRoot.Should().BeFalse();
                (await reopened.GetUserByIdAsync("usr_root", ct)).Should().NotBeNull();

                // Non-root user CAN be deleted
                var deletedViewer = await reopened.DeleteUserAsync("usr_viewer", ct);
                deletedViewer.Should().BeTrue();
                (await reopened.GetUserByIdAsync("usr_viewer", ct)).Should().BeNull();

                // Audit trail survives restart & telemetry clear
                var audit = await reopened.QueryAuditEntriesAsync(new AuditQueryOptions { Action = "UserCreated" }, ct);
                audit.TotalCount.Should().Be(1);
                audit.Items[0].Target.Should().Be("alice");
                audit.Items[0].Username.Should().Be("rootadmin");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task JsonLinesStorageProvider_ShouldPersistUsersAndAuditLogsAcrossRestart_AndProtectRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "rl_users_jsonl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var basePath = Path.Combine(tempDir, "telemetry.jsonl");

        try
        {
            var opts = new StorageOptions { FilePath = basePath };
            var (rootHash, rootSalt) = PasswordHasher.HashPassword("JsonlRoot#123");
            var (opHash, opSalt) = PasswordHasher.HashPassword("JsonlOp#123");

            using (var jsonl = new JsonLinesStorageProvider(opts, new RetentionOptions()))
            {
                await jsonl.SaveUserAsync(new DashboardUser
                {
                    Id = "usr_root",
                    Username = "admin",
                    DisplayName = "Root Admin",
                    PasswordHash = rootHash,
                    PasswordSalt = rootSalt,
                    Role = DashboardUserRole.Admin,
                    IsRoot = true,
                    IsActive = true
                }, ct);

                await jsonl.SaveUserAsync(new DashboardUser
                {
                    Id = "usr_op",
                    Username = "bob",
                    DisplayName = "Bob Operator",
                    PasswordHash = opHash,
                    PasswordSalt = opSalt,
                    Role = DashboardUserRole.Operator,
                    IsRoot = false,
                    IsActive = true
                }, ct);

                await jsonl.StoreAuditEntryAsync(new DashboardAuditEntry
                {
                    Username = "admin",
                    Role = "Admin",
                    Action = "LoginSuccess",
                    Target = "admin",
                    Details = "Interactive sign-in",
                    IpAddress = "10.0.0.5",
                    Success = true
                }, ct);

                await jsonl.ClearAsync(ct);
            }

            using (var reopened = new JsonLinesStorageProvider(opts, new RetentionOptions()))
            {
                var users = await reopened.GetUsersAsync(ct);
                users.Should().HaveCount(2);

                (await reopened.DeleteUserAsync("usr_root", ct)).Should().BeFalse();
                (await reopened.DeleteUserAsync("usr_op", ct)).Should().BeTrue();
                (await reopened.GetUsersAsync(ct)).Should().HaveCount(1);

                var audit = await reopened.QueryAuditEntriesAsync(new AuditQueryOptions { Query = "10.0.0.5" }, ct);
                audit.TotalCount.Should().Be(1);
                audit.Items[0].Action.Should().Be("LoginSuccess");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
