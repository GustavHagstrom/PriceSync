using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PriceSync.Modules.Agreements.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class RecommendationKnowledgeCutoff : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LatestObservedRecommendationCutoff",
                schema: "agreements",
                table: "price_agreements",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PriorRecommendationCutoff",
                schema: "agreements",
                table: "agreement_versions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PriorRecommendationCutoff",
                schema: "agreements",
                table: "agreement_version_withdrawals",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LatestObservedRecommendationCutoff",
                schema: "agreements",
                table: "price_agreements");

            migrationBuilder.DropColumn(
                name: "PriorRecommendationCutoff",
                schema: "agreements",
                table: "agreement_versions");

            migrationBuilder.DropColumn(
                name: "PriorRecommendationCutoff",
                schema: "agreements",
                table: "agreement_version_withdrawals");
        }
    }
}
