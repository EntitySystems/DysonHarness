using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DysonHarness.Migrations
{
    /// <inheritdoc />
    public partial class AddMcpOAuthCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "mcp_oauth_clients",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<string>(type: "TEXT", nullable: false),
                    Issuer = table.Column<string>(type: "TEXT", nullable: false),
                    RegistrationEndpoint = table.Column<string>(type: "TEXT", nullable: false),
                    RedirectUri = table.Column<string>(type: "TEXT", nullable: false),
                    TokenEndpointAuthMethod = table.Column<string>(type: "TEXT", nullable: false),
                    ClientSecretExpiresUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ProtectedValue = table.Column<byte[]>(type: "BLOB", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mcp_oauth_clients", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "mcp_oauth_credentials",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<string>(type: "TEXT", nullable: false),
                    WorkDirectoryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ServerId = table.Column<string>(type: "TEXT", nullable: false),
                    ResourceUri = table.Column<string>(type: "TEXT", nullable: false),
                    AuthorizationServer = table.Column<string>(type: "TEXT", nullable: false),
                    RevocationEndpoint = table.Column<string>(type: "TEXT", nullable: true),
                    CallbackPort = table.Column<int>(type: "INTEGER", nullable: true),
                    GrantedScopes = table.Column<string>(type: "TEXT", nullable: true),
                    ExpiresUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ProtectedValue = table.Column<byte[]>(type: "BLOB", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mcp_oauth_credentials", x => x.Id);
                    table.ForeignKey(
                        name: "FK_mcp_oauth_credentials_work_directories_WorkDirectoryId",
                        column: x => x.WorkDirectoryId,
                        principalTable: "work_directories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_mcp_oauth_clients_SubjectId",
                table: "mcp_oauth_clients",
                column: "SubjectId");

            migrationBuilder.CreateIndex(
                name: "IX_mcp_oauth_clients_SubjectId_Issuer",
                table: "mcp_oauth_clients",
                columns: new[] { "SubjectId", "Issuer" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_mcp_oauth_credentials_SubjectId",
                table: "mcp_oauth_credentials",
                column: "SubjectId");

            migrationBuilder.CreateIndex(
                name: "IX_mcp_oauth_credentials_SubjectId_WorkDirectoryId_ServerId",
                table: "mcp_oauth_credentials",
                columns: new[] { "SubjectId", "WorkDirectoryId", "ServerId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_mcp_oauth_credentials_WorkDirectoryId",
                table: "mcp_oauth_credentials",
                column: "WorkDirectoryId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "mcp_oauth_clients");

            migrationBuilder.DropTable(
                name: "mcp_oauth_credentials");
        }
    }
}
