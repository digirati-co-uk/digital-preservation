using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Storage.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddstagingreservationtoImportJob : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "staging_reserved_at",
                table: "import_jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "staging_reserved_bytes",
                table: "import_jobs",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "staging_waiting_since",
                table: "import_jobs",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "staging_reserved_at",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "staging_reserved_bytes",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "staging_waiting_since",
                table: "import_jobs");
        }
    }
}
