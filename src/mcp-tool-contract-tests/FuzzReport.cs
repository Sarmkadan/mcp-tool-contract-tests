using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>What happened when a fuzz case was sent to the server.</summary>
public enum FuzzOutcome
{
    /// <summary>Valid input produced a successful result.</summary>
    Success,

    /// <summary>Invalid input was rejected with a tool error or a JSON-RPC error. This is the desired behaviour.</summary>
    StructuredError,

    /// <summary>Invalid input was accepted as if it were valid. Reported as a warning.</summary>
    AcceptedInvalidInput,

    /// <summary>Valid input was rejected. Reported as a warning because business rules may be stricter than the schema.</summary>
    RejectedValidInput,

    /// <summary>The response was not a well-formed JSON-RPC or MCP tool result.</summary>
    MalformedResponse,

    /// <summary>The structured content did not satisfy the tool's declared output schema.</summary>
    OutputSchemaViolation,

    /// <summary>The server did not answer within the timeout.</summary>
    Hang,

    /// <summary>The server closed the connection.</summary>
    Crash,
}

/// <summary>Outcome of one fuzz case.</summary>
/// <param name="Case">The case that was sent.</param>
/// <param name="Outcome">The classified outcome.</param>
/// <param name="Detail">Extra information, such as the error message.</param>
/// <param name="Elapsed">Round-trip time.</param>
public sealed record FuzzResult(FuzzCase Case, FuzzOutcome Outcome, string? Detail, TimeSpan Elapsed)
{
    /// <summary>Gets a value indicating whether this outcome fails the run.</summary>
    public bool IsFailure => Outcome is FuzzOutcome.Crash or FuzzOutcome.Hang
        or FuzzOutcome.MalformedResponse or FuzzOutcome.OutputSchemaViolation;

    /// <summary>Gets a value indicating whether this outcome is a warning.</summary>
    public bool IsWarning => Outcome is FuzzOutcome.AcceptedInvalidInput or FuzzOutcome.RejectedValidInput;
}

/// <summary>Options for <see cref="McpServerUnderTest.FuzzToolAsync"/>.</summary>
public sealed class FuzzOptions
{
    /// <summary>Gets or sets the generator seed. Defaults to a fixed value so CI runs are reproducible.</summary>
    public int Seed { get; set; } = 20260101;

    /// <summary>Gets or sets how long to wait for each call before reporting a hang.</summary>
    public TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets how many <see cref="FuzzOutcome.Hang"/> results in a row stop the run. Zero or less disables the limit.</summary>
    public int MaxConsecutiveHangs { get; set; } = 3;

    /// <summary>Gets or sets a value indicating whether failures raise <see cref="FuzzFailureException"/>.</summary>
    public bool ThrowOnFailure { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether warnings also fail the run.</summary>
    public bool TreatWarningsAsFailures { get; set; }

    /// <summary>Gets or sets an optional sink for progress lines, for example <c>ITestOutputHelper.WriteLine</c>.</summary>
    public Action<string>? Output { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of characters of each case's JSON arguments shown in progress lines and in the report.
    /// Longer arguments are cut and followed by their full length. The full arguments stay on the case.
    /// </summary>
    public int MaxArgumentPreviewChars { get; set; } = FuzzReport.DefaultArgumentPreviewChars;
}

/// <summary>Aggregated fuzzing results for one tool.</summary>
public sealed class FuzzReport
{
    internal const int DefaultArgumentPreviewChars = 300;

    /// <summary>Initializes a new instance of the <see cref="FuzzReport"/> class.</summary>
    /// <param name="toolName">The fuzzed tool.</param>
    /// <param name="seed">The seed used.</param>
    /// <param name="results">Per-case results.</param>
    public FuzzReport(string toolName, int seed, IReadOnlyList<FuzzResult> results)
    {
        ToolName = toolName;
        Seed = seed;
        Results = results;
    }

    /// <summary>Gets the fuzzed tool name.</summary>
    public string ToolName { get; }

    /// <summary>Gets the seed used for generation.</summary>
    public int Seed { get; }

    /// <summary>Gets all results in the order they were sent.</summary>
    public IReadOnlyList<FuzzResult> Results { get; }

    /// <summary>Gets the reason the run stopped before every case was sent, or null when every case ran.</summary>
    public string? StoppedEarly { get; init; }

    /// <summary>Gets the failing results.</summary>
    public IEnumerable<FuzzResult> Failures => Results.Where(r => r.IsFailure);

    /// <summary>Gets the results reported as warnings.</summary>
    public IEnumerable<FuzzResult> Warnings => Results.Where(r => r.IsWarning);

    /// <summary>Gets a value indicating whether no case failed.</summary>
    public bool Passed => !Failures.Any();

    /// <summary>Gets or sets the argument preview limit used by <see cref="Format"/>, see <see cref="FuzzOptions.MaxArgumentPreviewChars"/>.</summary>
    internal int MaxArgumentPreviewChars { get; set; } = DefaultArgumentPreviewChars;

    /// <summary>Renders the report as plain text.</summary>
    /// <returns>The formatted report.</returns>
    public string Format()
    {
        var sb = new StringBuilder();
        sb.Append("Fuzzed '").Append(ToolName).Append("' with ").Append(Results.Count).Append(" case(s), seed ").Append(Seed)
          .Append(": ").Append(Failures.Count()).Append(" failure(s), ").Append(Warnings.Count()).Append(" warning(s)\n");
        foreach (var result in Results.Where(r => r.IsFailure || r.IsWarning))
        {
            sb.Append("  [").Append(result.IsFailure ? "FAIL" : "warn").Append("] ").Append(result.Outcome)
              .Append(" - ").Append(result.Case.Description).Append(" - arguments ").Append(Json.Preview(result.Case.Arguments, MaxArgumentPreviewChars));
            if (result.Detail is not null)
            {
                sb.Append(" - ").Append(result.Detail);
            }

            sb.Append('\n');
        }

        if (StoppedEarly is not null)
        {
            sb.Append("  stopped early: ").Append(StoppedEarly).Append('\n');
        }

        return sb.ToString();
    }
}

/// <summary>Thrown when fuzzing finds crashes, hangs or malformed responses.</summary>
public sealed class FuzzFailureException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="FuzzFailureException"/> class.</summary>
    public FuzzFailureException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FuzzFailureException"/> class.</summary>
    /// <param name="message">The error message.</param>
    public FuzzFailureException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FuzzFailureException"/> class.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The cause.</param>
    public FuzzFailureException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FuzzFailureException"/> class.</summary>
    /// <param name="report">The failing report.</param>
    public FuzzFailureException(FuzzReport report)
        : base(report?.Format())
    {
        Report = report;
    }

    /// <summary>Gets the failing report.</summary>
    public FuzzReport? Report { get; }
}

internal static class ToolFuzzRunner
{
    public static async Task<FuzzReport> RunAsync(
        McpServerUnderTest server, string toolName, int iterations, FuzzOptions options, CancellationToken cancellationToken)
    {
        var tools = await server.ListToolsAsync(cancellationToken).ConfigureAwait(false);
        var tool = tools.FirstOrDefault(t => Json.GetString(t, "name") == toolName)
            ?? throw new ArgumentException($"The server does not list a tool named '{toolName}'.", nameof(toolName));
        var inputSchema = tool["inputSchema"] as JsonObject ?? new JsonObject { ["type"] = "object" };
        var outputSchema = tool["outputSchema"] as JsonObject;

        var cases = new SchemaFuzzer(options.Seed).GenerateCases(inputSchema, iterations);
        var results = new List<FuzzResult>(cases.Count);
        var consecutiveHangs = 0;
        string? stoppedEarly = null;
        foreach (var fuzzCase in cases)
        {
            var stopwatch = Stopwatch.StartNew();
            FuzzResult result;
            try
            {
                var response = await server.CallToolAsync(toolName, fuzzCase.Arguments, options.CallTimeout, cancellationToken)
                    .ConfigureAwait(false);
                result = Classify(fuzzCase, response, outputSchema, stopwatch.Elapsed);
            }
            catch (McpRequestTimeoutException ex)
            {
                result = new FuzzResult(fuzzCase, FuzzOutcome.Hang, ex.Message, stopwatch.Elapsed);
            }
            catch (McpTransportClosedException ex)
            {
                result = new FuzzResult(fuzzCase, FuzzOutcome.Crash, ex.Message, stopwatch.Elapsed);
            }

            results.Add(result);
            options.Output?.Invoke($"{result.Outcome,-22} {fuzzCase.Description} {Json.Preview(fuzzCase.Arguments, options.MaxArgumentPreviewChars)}");
            if (result.Outcome == FuzzOutcome.Crash)
            {
                break;
            }

            consecutiveHangs = result.Outcome == FuzzOutcome.Hang ? consecutiveHangs + 1 : 0;
            if (options.MaxConsecutiveHangs > 0 && consecutiveHangs >= options.MaxConsecutiveHangs && results.Count < cases.Count)
            {
                stoppedEarly = $"{consecutiveHangs} consecutive hangs; {cases.Count - results.Count} case(s) not run";
                break;
            }
        }

        var report = new FuzzReport(toolName, options.Seed, results)
        {
            StoppedEarly = stoppedEarly,
            MaxArgumentPreviewChars = options.MaxArgumentPreviewChars,
        };
        var failed = !report.Passed || (options.TreatWarningsAsFailures && report.Warnings.Any());
        if (failed && options.ThrowOnFailure)
        {
            throw new FuzzFailureException(report);
        }

        return report;
    }

    internal static FuzzResult Classify(FuzzCase fuzzCase, JsonRpcResponse response, JsonObject? outputSchema, TimeSpan elapsed)
    {
        if (response.Problem is not null)
        {
            return new FuzzResult(fuzzCase, FuzzOutcome.MalformedResponse, response.Problem, elapsed);
        }

        if (response.Error is not null)
        {
            var detail = $"JSON-RPC error {response.Error.Code}: {response.Error.Message}";
            return new FuzzResult(fuzzCase, fuzzCase.ExpectValid ? FuzzOutcome.RejectedValidInput : FuzzOutcome.StructuredError, detail, elapsed);
        }

        if (response.Result is not JsonObject result)
        {
            return new FuzzResult(fuzzCase, FuzzOutcome.MalformedResponse, "tools/call result is not an object", elapsed);
        }

        if (result["content"] is not JsonArray content)
        {
            return new FuzzResult(fuzzCase, FuzzOutcome.MalformedResponse, "tools/call result has no 'content' array", elapsed);
        }

        if (Json.GetBool(result, "isError"))
        {
            var text = content.OfType<JsonObject>().Select(c => Json.GetString(c, "text")).FirstOrDefault(t => t is not null);
            return new FuzzResult(fuzzCase, fuzzCase.ExpectValid ? FuzzOutcome.RejectedValidInput : FuzzOutcome.StructuredError, text, elapsed);
        }

        if (!fuzzCase.ExpectValid)
        {
            return new FuzzResult(fuzzCase, FuzzOutcome.AcceptedInvalidInput, "the server returned a successful result", elapsed);
        }

        if (outputSchema is not null)
        {
            if (result["structuredContent"] is not JsonNode structured)
            {
                return new FuzzResult(fuzzCase, FuzzOutcome.OutputSchemaViolation, "outputSchema is declared but structuredContent is missing", elapsed);
            }

            var errors = JsonSchemaValidator.Validate(structured, outputSchema);
            if (errors.Count > 0)
            {
                return new FuzzResult(fuzzCase, FuzzOutcome.OutputSchemaViolation, string.Join("; ", errors), elapsed);
            }
        }

        return new FuzzResult(fuzzCase, FuzzOutcome.Success, null, elapsed);
    }
}
