using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sentrychan.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemoveOldWatchParties : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WatchPartyMessages");

            migrationBuilder.DropTable(
                name: "WatchPartyParticipants");

            migrationBuilder.DropTable(
                name: "WatchPartySessions");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WatchPartySessions",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    HostedSeriesId = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    HostedEpisodeNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    HostedSeriesTitle = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchPartySessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WatchPartySessions_Series_HostedSeriesId",
                        column: x => x.HostedSeriesId,
                        principalTable: "Series",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WatchPartyMessages",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SessionId = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    Sender = table.Column<string>(type: "TEXT", nullable: false),
                    SentAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchPartyMessages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WatchPartyMessages_WatchPartySessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "WatchPartySessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WatchPartyParticipants",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SessionId = table.Column<string>(type: "TEXT", nullable: false),
                    ConnectionId = table.Column<string>(type: "TEXT", nullable: false),
                    IsHost = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsMuted = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsReady = table.Column<bool>(type: "INTEGER", nullable: false),
                    Username = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchPartyParticipants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WatchPartyParticipants_WatchPartySessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "WatchPartySessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WatchPartyMessages_SessionId",
                table: "WatchPartyMessages",
                column: "SessionId");

            migrationBuilder.CreateIndex(
                name: "IX_WatchPartyParticipants_SessionId",
                table: "WatchPartyParticipants",
                column: "SessionId");

            migrationBuilder.CreateIndex(
                name: "IX_WatchPartySessions_HostedSeriesId",
                table: "WatchPartySessions",
                column: "HostedSeriesId");
        }
    }
}
