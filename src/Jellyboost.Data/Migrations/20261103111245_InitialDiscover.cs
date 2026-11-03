using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jellyboost.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialDiscover : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DiscoverCatalogBaselines",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    Date = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoverCatalogBaselines", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "DiscoverCatalogSeen",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    TmdbId = table.Column<int>(type: "INTEGER", nullable: false),
                    FirstSeen = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoverCatalogSeen", x => new { x.Key, x.TmdbId });
                });

            migrationBuilder.CreateTable(
                name: "DiscoverCatalogState",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    LastRun = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoverCatalogState", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DiscoverForYou",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Signature = table.Column<string>(type: "TEXT", nullable: false),
                    PageJson = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoverForYou", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "DiscoverRequests",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    UserName = table.Column<string>(type: "TEXT", nullable: true),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Seasons = table.Column<string>(type: "TEXT", nullable: false),
                    SearchedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoverRequests", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "DiscoverTitleMap",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    TmdbId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoverTitleMap", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "DiscoverTop10",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    Region = table.Column<string>(type: "TEXT", nullable: false),
                    Week = table.Column<string>(type: "TEXT", nullable: false),
                    FetchedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoverTop10", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DiscoverTop10Entries",
                columns: table => new
                {
                    Position = table.Column<int>(type: "INTEGER", nullable: false),
                    MediaType = table.Column<string>(type: "TEXT", nullable: false),
                    Rank = table.Column<int>(type: "INTEGER", nullable: false),
                    ShowTitle = table.Column<string>(type: "TEXT", nullable: false),
                    SeasonTitle = table.Column<string>(type: "TEXT", nullable: true),
                    TmdbId = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiscoverTop10Entries", x => x.Position);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DiscoverCatalogBaselines");

            migrationBuilder.DropTable(
                name: "DiscoverCatalogSeen");

            migrationBuilder.DropTable(
                name: "DiscoverCatalogState");

            migrationBuilder.DropTable(
                name: "DiscoverForYou");

            migrationBuilder.DropTable(
                name: "DiscoverRequests");

            migrationBuilder.DropTable(
                name: "DiscoverTitleMap");

            migrationBuilder.DropTable(
                name: "DiscoverTop10");

            migrationBuilder.DropTable(
                name: "DiscoverTop10Entries");
        }
    }
}
