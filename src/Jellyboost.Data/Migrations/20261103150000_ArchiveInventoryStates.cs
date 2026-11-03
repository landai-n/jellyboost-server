using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jellyboost.Data.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(JellyboostDbContext))]
    [Migration("20261103150000_ArchiveInventoryStates")]
    public partial class ArchiveInventoryStates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ArrSnapshot",
                table: "StorageTier",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(name: "IX_StorageTier_LtsPath", table: "StorageTier", column: "LtsPath");
            migrationBuilder.CreateIndex(name: "IX_StorageTier_SeasonId", table: "StorageTier", column: "SeasonId");
            migrationBuilder.CreateIndex(name: "IX_StorageTier_SeriesId", table: "StorageTier", column: "SeriesId");
            migrationBuilder.CreateIndex(name: "IX_StorageTier_StsPath", table: "StorageTier", column: "StsPath");

            migrationBuilder.CreateTable(
                name: "LtsDeleteRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    FileId = table.Column<Guid>(type: "TEXT", nullable: true),
                    LtsPath = table.Column<string>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: false),
                    Bytes = table.Column<long>(type: "INTEGER", nullable: false),
                    RequestedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LtsDeleteRequests", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "LtsDeleteRequests");
            migrationBuilder.DropIndex(name: "IX_StorageTier_LtsPath", table: "StorageTier");
            migrationBuilder.DropIndex(name: "IX_StorageTier_SeasonId", table: "StorageTier");
            migrationBuilder.DropIndex(name: "IX_StorageTier_SeriesId", table: "StorageTier");
            migrationBuilder.DropIndex(name: "IX_StorageTier_StsPath", table: "StorageTier");
            migrationBuilder.DropColumn(name: "ArrSnapshot", table: "StorageTier");
        }
    }
}
