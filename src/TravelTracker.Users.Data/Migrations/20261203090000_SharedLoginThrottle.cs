using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TravelTracker.Users.Data.Migrations;

/** Adds an ephemeral PostgreSQL sign-in throttle shared by Users replicas. */
[DbContext(typeof(UsersDbContext))]
[Migration("20261203090000_SharedLoginThrottle")]
public sealed class SharedLoginThrottle : Migration
{
    /** @inheritdoc */
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "LoginThrottle" (
            "Key" character(64) PRIMARY KEY,
            "Failures" timestamp with time zone[] NOT NULL,
            "LockedUntil" timestamp with time zone,
            "ExpiresAt" timestamp with time zone NOT NULL
        );
        CREATE INDEX "IX_LoginThrottle_ExpiresAt" ON "LoginThrottle" ("ExpiresAt");
        """);

    /** @inheritdoc */
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("LoginThrottle");
}
