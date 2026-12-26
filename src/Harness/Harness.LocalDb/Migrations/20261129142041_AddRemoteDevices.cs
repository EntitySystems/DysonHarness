using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DysonHarness.Migrations
{
    /// <inheritdoc />
    public partial class AddRemoteDevices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "remote_devices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Platform = table.Column<string>(type: "TEXT", nullable: false),
                    AppVersion = table.Column<string>(type: "TEXT", nullable: false),
                    TokenId = table.Column<string>(type: "TEXT", maxLength: 22, nullable: false),
                    SecretHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastSeenUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_remote_devices", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "remote_pairing_requests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<string>(type: "TEXT", nullable: false),
                    TicketHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    DeviceName = table.Column<string>(type: "TEXT", nullable: false),
                    Platform = table.Column<string>(type: "TEXT", nullable: false),
                    AppVersion = table.Column<string>(type: "TEXT", nullable: false),
                    PairingCode = table.Column<string>(type: "TEXT", maxLength: 6, nullable: false),
                    RemoteAddress = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DecidedUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExpiresUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DeviceId = table.Column<Guid>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_remote_pairing_requests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_remote_pairing_requests_remote_devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "remote_devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_remote_devices_SubjectId",
                table: "remote_devices",
                column: "SubjectId");

            migrationBuilder.CreateIndex(
                name: "IX_remote_devices_TokenId",
                table: "remote_devices",
                column: "TokenId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_remote_pairing_requests_DeviceId",
                table: "remote_pairing_requests",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_remote_pairing_requests_SubjectId",
                table: "remote_pairing_requests",
                column: "SubjectId");

            migrationBuilder.CreateIndex(
                name: "IX_remote_pairing_requests_TicketHash",
                table: "remote_pairing_requests",
                column: "TicketHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "remote_pairing_requests");

            migrationBuilder.DropTable(
                name: "remote_devices");
        }
    }
}
