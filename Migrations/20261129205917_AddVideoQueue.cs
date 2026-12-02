using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClanGuardBot.Migrations
{
    /// <inheritdoc />
    public partial class AddVideoQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PosterPingedUtc",
                table: "VideoSubmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "QueuePosition",
                table: "VideoSubmissions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "QueueUploadAttempts",
                table: "VideoSubmissions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "QueuedFilePath",
                table: "VideoSubmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "QueuedUtc",
                table: "VideoSubmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SlotUploadStartedUtc",
                table: "VideoSubmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastQueueSlotUtc",
                table: "BotStates",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<ulong>(
                name: "MediaPanelMessageId",
                table: "BotStates",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<ulong>(
                name: "VideoQueuePanelMessageId",
                table: "BotStates",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "YouTubeScheduleTimes",
                table: "BotStates",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PosterPingedUtc",
                table: "VideoSubmissions");

            migrationBuilder.DropColumn(
                name: "QueuePosition",
                table: "VideoSubmissions");

            migrationBuilder.DropColumn(
                name: "QueueUploadAttempts",
                table: "VideoSubmissions");

            migrationBuilder.DropColumn(
                name: "QueuedFilePath",
                table: "VideoSubmissions");

            migrationBuilder.DropColumn(
                name: "QueuedUtc",
                table: "VideoSubmissions");

            migrationBuilder.DropColumn(
                name: "SlotUploadStartedUtc",
                table: "VideoSubmissions");

            migrationBuilder.DropColumn(
                name: "LastQueueSlotUtc",
                table: "BotStates");

            migrationBuilder.DropColumn(
                name: "MediaPanelMessageId",
                table: "BotStates");

            migrationBuilder.DropColumn(
                name: "VideoQueuePanelMessageId",
                table: "BotStates");

            migrationBuilder.DropColumn(
                name: "YouTubeScheduleTimes",
                table: "BotStates");
        }
    }
}
