using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using HookRelay.Application;
using HookRelay.Domain;
using HookRelay.Webhooks;

namespace HookRelay.Worker;

public sealed class WebhookExecutor(
    IHttpClientFactory clients, SigningSecrets secrets, TimeProvider clock)
{
    public const string TraceSource = "HookRelay.Worker.Delivery";
    private static readonly ActivitySource Trace = new(TraceSource);

    public async Task<DeliveryOutcome> ExecuteAsync(ClaimedDelivery job, TimeSpan lease, CancellationToken stoppingToken)
    {
        using var activity = ActivityContext.TryParse(job.TraceParent, null, out var origin)
            ? Trace.StartActivity("webhook.attempt", ActivityKind.Consumer, origin)
            : Trace.StartActivity("webhook.attempt", ActivityKind.Consumer);
        activity?.SetTag("hookrelay.organization.id", job.OrganizationId);
        activity?.SetTag("hookrelay.event.id", job.EventId);
        activity?.SetTag("hookrelay.delivery.id", job.Id);
        activity?.SetTag("hookrelay.attempt", job.AttemptNumber);

        var started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var requestBudget = Math.Min(job.TimeoutSeconds, lease.TotalSeconds - 3);
        deadline.CancelAfter(TimeSpan.FromSeconds(requestBudget));

        try
        {
            var destination = new Uri(job.EndpointUrl, UriKind.Absolute);
            var body = BuildBody(job, destination);
            using var request = new HttpRequestMessage(HttpMethod.Post, destination);
            request.Content = new ReadOnlyMemoryContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var timestamp = clock.GetUtcNow().ToUnixTimeSeconds();
            request.Headers.Add(WebhookSigning.DeliveryHeader, job.Id.ToString("D"));
            request.Headers.Add(WebhookSigning.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add(WebhookSigning.AttemptHeader, job.AttemptNumber.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add(WebhookSigning.SignatureHeader, WebhookSigning.Sign(
                secrets.Unprotect(job.ProtectedSecret), job.Id, timestamp, body.Span));

            using var client = clients.CreateClient(job.IsDemo ? WebhookTransport.DemoClient : WebhookTransport.ExternalClient);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            activity?.SetTag("http.response.status_code", status);
            if (RetryRules.IsSuccessful(status))
                return Outcome(status, "delivered", "The destination acknowledged the delivery.", temporary: false);

            return Outcome(status, RetryRules.ClassifyHttp(status), $"The destination returned HTTP {status}.",
                RetryRules.IsTemporary(status), response.Headers.RetryAfter);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            return Outcome(null, "request_timeout", "The destination exceeded the request deadline.", temporary: true);
        }
        catch (Exception exception) when (exception is DestinationRejectedException
            || exception is HttpRequestException { InnerException: DestinationRejectedException })
        {
            return Outcome(null, "destination_rejected", "Destination policy prevented the request.", temporary: false);
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return Outcome(null, "tls_error", "The destination TLS connection could not be established.", temporary: false);
        }
        catch (HttpRequestException)
        {
            return Outcome(null, "transport_error", "The destination connection did not return a usable response.", temporary: true);
        }
        catch (Exception exception) when (exception is CryptographicException or UriFormatException or ArgumentException)
        {
            return Outcome(null, "destination_configuration", "The destination configuration could not be used.", temporary: false);
        }

        DeliveryOutcome Outcome(int? statusCode, string classification, string detail, bool temporary,
            RetryConditionHeaderValue? retryAfter = null)
        {
            var duration = (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            var next = temporary ? RetryRules.Schedule(clock.GetUtcNow(), job.RunStartedAt, job.RunAttemptNumber,
                job.MaxAttempts, TimeSpan.FromSeconds(job.MaxRetryAgeSeconds), TimeSpan.FromSeconds(job.RetryBaseSeconds),
                retryAfter, Random.Shared.NextDouble()) : null;
            var state = classification == "delivered" ? DeliveryStatus.Delivered
                : next.HasValue ? DeliveryStatus.RetryScheduled : DeliveryStatus.DeadLettered;
            activity?.SetTag("hookrelay.result", classification);
            if (state != DeliveryStatus.Delivered)
                activity?.SetStatus(ActivityStatusCode.Error, classification);
            return new DeliveryOutcome(statusCode, duration, classification, detail, next, state);
        }
    }

    private static ReadOnlyMemory<byte> BuildBody(ClaimedDelivery job, Uri destination)
    {
        var body = new ArrayBufferWriter<byte>();
        using var json = new Utf8JsonWriter(body);
        json.WriteStartObject();
        json.WriteString("id", job.EventId);
        json.WriteString("deliveryId", job.Id);
        json.WriteString("type", job.EventType);
        json.WriteString("createdAt", job.OccurredAt);
        if (job.IsDemo)
            json.WriteString("demoDestination", destination.AbsolutePath);
        json.WritePropertyName("data");
        json.WriteRawValue(job.Payload);
        json.WriteEndObject();
        json.Flush();
        return body.WrittenMemory;
    }
}
