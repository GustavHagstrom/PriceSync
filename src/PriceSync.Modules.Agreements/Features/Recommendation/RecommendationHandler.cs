using System.Data;
using Microsoft.EntityFrameworkCore;
using PriceSync.Modules.Agreements.Contracts;
using PriceSync.Modules.Agreements.Models;
using PriceSync.Modules.Agreements.Persistence;
using PriceSync.Modules.OrganizationAccess.Contracts;
using PriceSync.Modules.TradingRelationships.Contracts;

namespace PriceSync.Modules.Agreements.Features.Recommendation;

internal sealed class RecommendationHandler(AgreementsDbContext db, AgreementVersionReader reader,
    ICurrentPerson person, ICurrentOrganization organization, IOrganizationAuthorizer authorizer,
    ITradingRelationshipReader relationships)
{
    internal async Task<RecommendationResult> HandleAsync(RecommendationQuery query, CancellationToken cancellationToken)
    {
        if (organization.OrganizationId is not { } acting) return new RecommendationResult.ActingOrganizationRequired();
        if (!await authorizer.HasCapabilityAsync(person.PersonId, acting, OrganizationCapability.ReadAgreements, cancellationToken))
            return new RecommendationResult.Forbidden();
        if (query.AgreementId == Guid.Empty) return new RecommendationResult.NotFound();

        var id = new AgreementId(query.AgreementId);
        var agreement = await db.PriceAgreements.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (agreement is null) return new RecommendationResult.NotFound();
        var relationship = await relationships.GetAsync(agreement.TradingRelationshipId, cancellationToken);
        if (relationship is null || (relationship.SupplierOrganizationId != acting && relationship.CustomerOrganizationId != acting))
            return new RecommendationResult.NotFound();

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Wait for in-flight publications and withdrawals before reading the committed facts.
        // Read Committed gives the following query a fresh snapshot after the lock is acquired.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT 1 FROM agreements.price_agreements WHERE "Id" = {id.Value} FOR UPDATE
            """, cancellationToken);
        var version = await db.Versions.AsNoTracking()
            .Where(x => x.AgreementId == id && x.PublishedAt <= query.KnowledgeCutoff
                && (x.PriorRecommendationCutoff == null || x.PriorRecommendationCutoff < query.KnowledgeCutoff)
                && x.ValidFrom <= query.EvaluatedDate && (x.ValidTo == null || x.ValidTo >= query.EvaluatedDate)
                && !db.Withdrawals.Any(w => w.VersionId == x.Id && w.WithdrawnAt <= query.KnowledgeCutoff
                    && (w.PriorRecommendationCutoff == null || w.PriorRecommendationCutoff < query.KnowledgeCutoff)))
            .OrderByDescending(x => x.ValidFrom).ThenByDescending(x => x.PublishedAt).ThenByDescending(x => x.Ordinal)
            .FirstOrDefaultAsync(cancellationToken);

        if (query.IsHistorical)
        {
            // Future cutoffs are provisional and cannot delay visibility of later writes.
            await db.PriceAgreements
                .Where(x => x.Id == id && (x.LatestObservedRecommendationCutoff == null ||
                    x.LatestObservedRecommendationCutoff < query.KnowledgeCutoff))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LatestObservedRecommendationCutoff,
                    query.KnowledgeCutoff), cancellationToken);
        }

        var facts = version is null ? null : await reader.ReadFactsAsync(version, cancellationToken);
        var recommendation = facts is null
            ? null
            : VersionResponse.From(facts with { Withdrawal = null }, query.EvaluatedDate);
        await transaction.CommitAsync(cancellationToken);
        return new RecommendationResult.Success(recommendation);
    }
}
