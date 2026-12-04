using JobPortal.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JobPortal.Infrastructure.Migrations
{
    /// <summary>
    /// Adds candidate_profiles.current_location_address: the readable place
    /// name (suburb, city, state, country) resolved from the candidate's
    /// live coordinates, shown to recruiters.
    /// </summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261204090000_AddCandidateCurrentLocationAddress")]
    public partial class AddCandidateCurrentLocationAddress : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "current_location_address",
                table: "candidate_profiles",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "current_location_address",
                table: "candidate_profiles");
        }
    }
}