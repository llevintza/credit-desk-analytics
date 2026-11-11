using Desk.Data.App;
using Desk.Data.App.Migrations;
using Desk.Data.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Desk.Data.Tests;

/// <summary>
/// ADR-0029 §5, #540: <c>auth.users.is_demo</c>. An expand-only migration, and an insert that doesn't name the column
/// (what the app version before this one does) gets <c>false</c>.
/// </summary>
public sealed class DemoAccountMarkerTests(MigratedDatabase db) : IClassFixture<MigratedDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_model_maps_is_demo_on_auth_users()
    {
        using var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost").Options);
        var users = ctx.Model.FindEntityType(typeof(DeskUser))!;
        var demo = users.FindProperty(nameof(DeskUser.IsDemo))!;
        Assert.Equal("is_demo", demo.GetColumnName());
        Assert.False(demo.IsNullable);
    }

    [Fact]
    public void The_migration_only_adds_one_column_with_a_false_default()
    {
        var migration = new DemoAccountMarker();
        var add = Assert.IsType<AddColumnOperation>(Assert.Single(migration.UpOperations));
        Assert.Equal(("auth", "users", "is_demo", "boolean"), (add.Schema, add.Table, add.Name, add.ColumnType));
        Assert.False(add.IsNullable);
        Assert.Equal(false, add.DefaultValue);
        var drop = Assert.IsType<DropColumnOperation>(Assert.Single(migration.DownOperations));
        Assert.Equal(("auth", "users", "is_demo"), (drop.Schema, drop.Table, drop.Name));
    }

    [Fact]
    public async Task An_insert_that_does_not_name_the_column_is_not_a_demo_account()
    {
        var id = Guid.NewGuid();
        var email = $"old-app-{id:N}@example.com";
        await using var conn = await db.OpenAsync();
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO auth.users (id, user_name, email, email_confirmed, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, is_disabled, expires_at) "
            + "VALUES (@id, @e, @e, true, false, false, true, 0, false, now())", conn))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("e", email);
            await insert.ExecuteNonQueryAsync(Ct);
        }

        await using var read = new NpgsqlCommand("SELECT is_demo FROM auth.users WHERE id = @id", conn);
        read.Parameters.AddWithValue("id", id);
        Assert.Equal(false, await read.ExecuteScalarAsync(Ct));
    }
}
