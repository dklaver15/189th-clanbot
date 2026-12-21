using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClanGuardBot.Migrations
{
    /// <inheritdoc />
    public partial class AddGzwTracker : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GzwMemberTasks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GuildId = table.Column<ulong>(type: "INTEGER", nullable: false),
                    UserId = table.Column<ulong>(type: "INTEGER", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskName = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GzwMemberTasks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GzwPingOptOuts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GuildId = table.Column<ulong>(type: "INTEGER", nullable: false),
                    UserId = table.Column<ulong>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GzwPingOptOuts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GzwSquads",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GuildId = table.Column<ulong>(type: "INTEGER", nullable: false),
                    ChannelId = table.Column<ulong>(type: "INTEGER", nullable: false),
                    MessageId = table.Column<ulong>(type: "INTEGER", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: false),
                    TaskName = table.Column<string>(type: "TEXT", nullable: false),
                    StartedByUserId = table.Column<ulong>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ClosedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GzwSquads", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GzwSquadMembers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GzwSquadId = table.Column<int>(type: "INTEGER", nullable: false),
                    UserId = table.Column<ulong>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GzwSquadMembers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GzwSquadMembers_GzwSquads_GzwSquadId",
                        column: x => x.GzwSquadId,
                        principalTable: "GzwSquads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GzwMemberTasks_GuildId_Status",
                table: "GzwMemberTasks",
                columns: new[] { "GuildId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_GzwMemberTasks_GuildId_UserId_TaskId",
                table: "GzwMemberTasks",
                columns: new[] { "GuildId", "UserId", "TaskId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GzwPingOptOuts_GuildId_UserId",
                table: "GzwPingOptOuts",
                columns: new[] { "GuildId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GzwSquadMembers_GzwSquadId_UserId",
                table: "GzwSquadMembers",
                columns: new[] { "GzwSquadId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GzwSquads_GuildId_CreatedAtUtc",
                table: "GzwSquads",
                columns: new[] { "GuildId", "CreatedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GzwMemberTasks");

            migrationBuilder.DropTable(
                name: "GzwPingOptOuts");

            migrationBuilder.DropTable(
                name: "GzwSquadMembers");

            migrationBuilder.DropTable(
                name: "GzwSquads");
        }
    }
}
