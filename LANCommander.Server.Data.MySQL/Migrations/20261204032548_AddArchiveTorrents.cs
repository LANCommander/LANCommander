using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LANCommander.Server.Data.MySQL.Migrations
{
    /// <inheritdoc />
    public partial class AddArchiveTorrents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ArchiveTorrents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    ArchiveId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    InfoHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    PieceLength = table.Column<int>(type: "int", nullable: false),
                    ArchiveLength = table.Column<long>(type: "bigint", nullable: false),
                    ArchiveLastWriteTimeUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Data = table.Column<byte[]>(type: "longblob", nullable: false),
                    CreatedOn = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    CreatedById = table.Column<Guid>(type: "char(36)", nullable: true, collation: "ascii_general_ci"),
                    UpdatedOn = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedById = table.Column<Guid>(type: "char(36)", nullable: true, collation: "ascii_general_ci")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ArchiveTorrents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ArchiveTorrents_Archive_ArchiveId",
                        column: x => x.ArchiveId,
                        principalTable: "Archive",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ArchiveTorrents_Users_CreatedById",
                        column: x => x.CreatedById,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_ArchiveTorrents_Users_UpdatedById",
                        column: x => x.UpdatedById,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_ArchiveTorrents_ArchiveId",
                table: "ArchiveTorrents",
                column: "ArchiveId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ArchiveTorrents_CreatedById",
                table: "ArchiveTorrents",
                column: "CreatedById");

            migrationBuilder.CreateIndex(
                name: "IX_ArchiveTorrents_InfoHash",
                table: "ArchiveTorrents",
                column: "InfoHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ArchiveTorrents_UpdatedById",
                table: "ArchiveTorrents",
                column: "UpdatedById");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ArchiveTorrents");
        }
    }
}
