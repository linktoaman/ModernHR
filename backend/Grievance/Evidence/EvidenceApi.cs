using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace HRConnect.Grievance.Evidence;

internal static class EvidenceApi
{
    public static void AddEvidence(this IServiceCollection services)
    {
        services.AddScoped(provider => new EvidenceStore(provider.GetRequiredService<PostgresCaseStore>(),
            provider.GetRequiredService<Npgsql.NpgsqlDataSource>(), provider.GetRequiredService<IPrivateEvidenceObjects>()));
        services.AddScoped<IEvidenceMaintenance>(provider => provider.GetRequiredService<EvidenceStore>());
    }

    public static void MapEvidence(this RouteGroupBuilder staff)
    {
        var evidence = staff.MapGroup("/cases/{caseId:guid}/evidence");
        evidence.MapPost("", (HttpContext context, Guid caseId) => StaffQueueApi.WithRuntimeAsync(context, async cases =>
        {
            var services = context.RequestServices;
            var pilot = services.GetRequiredService<IOptions<PilotConfiguration>>().Value;
            var policy = services.GetService<IApprovedEvidencePolicy>();
            var rules = policy?.ForPilot(pilot.ReviewedRevision!, pilot.Jurisdiction!);
            if (rules is null || rules.ReviewedRevision != pilot.ReviewedRevision || rules.MaxBytes <= 0
                || rules.PendingLifetime <= TimeSpan.Zero || rules.AvailableRetention <= TimeSpan.Zero
                || rules.MediaTypes.Count == 0 || services.GetService<IPrivateEvidenceObjects>() is not { } objects)
            {
                return Unavailable();
            }

            var uploader = new EvidenceUpload(services.GetRequiredService<EvidenceStore>(), objects, policy!, cases);
            return await uploader.SaveAsync(StaffAccess.ActorReference(context.User), caseId,
                token => ReadContentAsync(context.Request, rules, token), rules, context.RequestAborted);
        }));

        evidence.MapGet("/{evidenceId:guid}", (HttpContext context, Guid caseId, Guid evidenceId) =>
            StaffQueueApi.WithRuntimeAsync(context, cases => DownloadAsync(context, new(caseId, evidenceId), cases,
                context.RequestServices.GetService<IPrivateEvidenceObjects>(), cases)));
    }

    internal static async Task<IResult> DownloadAsync(HttpContext context, CaseEvidenceReference reference,
        ICaseEvidenceAccess access, IPrivateEvidenceStore? objects, IRestrictedAudit audit)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        if (objects is null)
        {
            await audit.AppendAsync(new(StaffAccess.ActorReference(context.User), AuditAction.EvidenceRead,
                DateTimeOffset.UtcNow, null, AuditResult.Failed), context.RequestAborted);
            return ApiErrors.CaseUnavailable();
        }

        var delivery = new EvidenceDelivery(access, objects, audit);
        var stream = await delivery.OpenAsync(context.User, reference, context.RequestAborted);
        return stream is null ? ApiErrors.CaseUnavailable()
            : Results.File(stream, "application/octet-stream", fileDownloadName: "evidence");
    }

    internal static IResult Unavailable() => Results.Json(new ApiError("evidence_unavailable"), statusCode: 503);

    private static async Task<EvidenceContent?> ReadContentAsync(HttpRequest request, ApprovedEvidenceRules rules,
        CancellationToken token)
    {
        const int framingBudget = 32 * 1024;
        var maxRequestBytes = (long)rules.MaxBytes + framingBudget;
        if (request.Headers["X-HRConnect-Upload"] != "1" || request.ContentLength is not { } length
            || length <= 0 || length > maxRequestBytes
            || !MediaTypeHeaderValue.TryParse(request.ContentType, out var envelope)
            || !string.Equals(envelope.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(envelope.Boundary).Value is not { Length: > 0 and <= 70 } boundary)
        {
            return null;
        }

        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } requestLimit)
        {
            requestLimit.MaxRequestBodySize = maxRequestBytes;
        }

        var reader = new MultipartReader(boundary, request.Body) { BodyLengthLimit = rules.MaxBytes };
        var section = await reader.ReadNextSectionAsync(token);
        if (section is null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
            || !disposition.IsFileDisposition() || HeaderUtilities.RemoveQuotes(disposition.Name).Value != "file"
            || !MediaTypeHeaderValue.TryParse(section.ContentType, out var media) || media.Parameters.Count != 0
            || media.MediaType.Value is not { } mediaType || !rules.MediaTypes.Contains(mediaType, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        using var buffer = new MemoryStream();
        await section.Body.CopyToAsync(buffer, token);
        return buffer.Length > 0 && await reader.ReadNextSectionAsync(token) is null
            ? new(mediaType.ToLowerInvariant(), buffer.ToArray()) : null;
    }
}

internal sealed class EvidenceUpload(IEvidenceUploadRecords records, IPrivateEvidenceObjects objects,
    IApprovedEvidencePolicy policy, IRestrictedAudit audit)
{
    public async Task<IResult> SaveAsync(Guid? actor, Guid caseId, Func<CancellationToken, Task<EvidenceContent?>> read,
        ApprovedEvidenceRules rules, CancellationToken token)
    {
        var reference = new CaseEvidenceReference(caseId, Guid.NewGuid());
        var needsCleanup = true;
        try
        {
            if (!await records.ReserveAsync(actor, reference, rules, token))
            {
                needsCleanup = false;
                return ApiErrors.CaseUnavailable();
            }

            EvidenceContent? content;
            try
            {
                content = await read(token);
            }
            catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException)
            {
                content = null;
            }
            if (content is null || content.Bytes.Length == 0 || content.Bytes.Length > rules.MaxBytes
                || !rules.MediaTypes.Contains(content.MediaType, StringComparer.OrdinalIgnoreCase)
                || !await policy.IsSafeAsync(content.Bytes, content.MediaType, token))
            {
                await RecordFailureAsync(actor);
                return Results.BadRequest(new ApiError("evidence_rejected"));
            }

            var status = await records.PublishAsync(actor, reference, content, rules,
                cancellationToken => objects.PutNewAsync(reference, content.Bytes, cancellationToken), token);
            needsCleanup = status != StaffActionStatus.Applied;
            return status switch
            {
                StaffActionStatus.Applied => Results.Ok(new { reference.EvidenceId, Status = "available" }),
                StaffActionStatus.Unavailable => ApiErrors.CaseUnavailable(),
                StaffActionStatus.Stale => Results.Conflict(new ApiError("case_revision_conflict")),
                _ => EvidenceApi.Unavailable()
            };
        }
        catch (EvidencePublicationUncertainException)
        {
            await RecordFailureAsync(actor);
            return Results.Json(new ApiError("evidence_status_unknown"), statusCode: 503);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            await RecordFailureAsync(actor);
            return EvidenceApi.Unavailable();
        }
        finally
        {
            if (needsCleanup)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await records.DiscardPendingAsync(reference, timeout.Token);
                }
                catch (Exception)
                {
                    await RecordFailureAsync(actor);
                }
            }
        }
    }

    private async Task RecordFailureAsync(Guid? actor)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await audit.AppendAsync(new(actor, AuditAction.EvidenceWrite, DateTimeOffset.UtcNow, null, AuditResult.Failed),
            timeout.Token);
    }
}
