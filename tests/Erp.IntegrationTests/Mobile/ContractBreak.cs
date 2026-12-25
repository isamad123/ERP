using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Erp.IntegrationTests.Mobile;

/// <summary>
/// A server changed on purpose (slice S1.76a Build item 3, the deliberate-break proof): inside the real host, in front of everything, it changes the answers of <c>/api/test/sync/notes</c> the way a careless release would.
/// The replay of the frozen calls must then fail and name the place; an answer that only gained a field must pass.
/// </summary>
internal sealed class ContractBreak : IStartupFilter
{
    /// <summary>The change in force; null leaves every answer alone.</summary>
    public static string? Current { get; set; }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, inner) =>
        {
            if (Current is not { } change || !context.Request.Path.StartsWithSegments("/api/test/sync/notes"))
            {
                await inner(context);
                return;
            }

            if (change == "new_required_field")
            {
                context.Request.EnableBuffering();
                using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
                var sent = await reader.ReadToEndAsync(context.RequestAborted);
                context.Request.Body.Position = 0;
                if (!sent.Contains("\"category\"", StringComparison.Ordinal))
                {
                    await Results.Problem(statusCode: 400, title: "errors.data.required").ExecuteAsync(context);
                    return;
                }
            }

            var original = context.Response.Body;
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            await inner(context);
            context.Response.Body = original;
            var answer = JsonNode.Parse(Encoding.UTF8.GetString(buffer.ToArray()))!.AsObject();
            switch (change)
            {
                case "field_renamed":
                    answer["resultReference"] = answer["resultRef"]?.DeepClone();
                    answer.Remove("resultRef");
                    break;
                case "field_retyped":
                    answer["receivedAt"] = 1_766_000_000;
                    break;
                case "word_changed" when answer["outcome"] is not null:
                    answer["outcome"] = "ok";
                    break;
                case "error_code_changed" when context.Response.StatusCode >= 400:
                    answer["title"] = "errors.sync.key_used_before";
                    break;
                case "status_changed" when context.Response.StatusCode is 201 or 202:
                    context.Response.StatusCode = 200;
                    break;
                case "header_gone":
                    context.Response.Headers.Remove("X-Received-At");
                    break;
                case "field_added":
                    answer["sentBy"] = "somebody";
                    break;
            }

            var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString());
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
        });
        next(app);
    };
}
