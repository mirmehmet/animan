using System.Net;
using AniMan.Core.Common;

namespace AniMan.Infrastructure.Http;

/// <summary>The cover client only performs GETs. Check each CDN destination before sending.</summary>
internal sealed class CoverRedirectHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is not { } uri ||
            !HttpUrlGuard.IsTrustedCoverUrl(uri.AbsoluteUri))
            throw new HttpRequestException("Blocked cover request.");

        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        for (int hop = 0; response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
            or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect; hop++)
        {
            using (response)
            {
                if (hop >= 5 || response.Headers.Location is not { } location ||
                    !Uri.TryCreate(uri, location, out var next) ||
                    (uri.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps) ||
                    !HttpUrlGuard.IsTrustedCoverUrl(next.AbsoluteUri))
                    throw new HttpRequestException("Blocked cover redirect.");
                uri = next;
            }

            using var follow = new HttpRequestMessage(HttpMethod.Get, uri);
            foreach (var agent in request.Headers.UserAgent) follow.Headers.UserAgent.Add(agent);
            response = await base.SendAsync(follow, ct).ConfigureAwait(false);
        }
        return response;
    }
}
