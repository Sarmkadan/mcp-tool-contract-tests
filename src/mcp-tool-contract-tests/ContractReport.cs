using System.Text;

namespace McpToolContractTests;

/// <summary>How a contract change affects existing clients.</summary>
public enum ChangeSeverity
{
    /// <summary>Informational only, for example a changed description.</summary>
    Info,

    /// <summary>Backwards compatible addition or relaxation.</summary>
    Additive,

    /// <summary>Existing clients may break.</summary>
    Breaking,
}

/// <summary>A single difference between the baseline snapshot and the running server.</summary>
/// <param name="Severity">Impact of the change.</param>
/// <param name="Path">Location, for example <c>tools/search/inputSchema/properties/limit</c>.</param>
/// <param name="Message">Human readable explanation.</param>
public sealed record ContractChange(ChangeSeverity Severity, string Path, string Message);

/// <summary>Result of comparing a server against its stored snapshot.</summary>
public sealed class ContractReport
{
    /// <summary>Initializes a new instance of the <see cref="ContractReport"/> class.</summary>
    /// <param name="changes">Detected changes.</param>
    /// <param name="snapshotPath">Snapshot file that was used or written.</param>
    /// <param name="baselineWritten">Whether the snapshot file was (re)written during this run.</param>
    public ContractReport(IEnumerable<ContractChange> changes, string? snapshotPath = null, bool baselineWritten = false)
    {
        ArgumentNullException.ThrowIfNull(changes);
        Changes = [.. changes.OrderByDescending(c => c.Severity).ThenBy(c => c.Path, StringComparer.Ordinal)];
        SnapshotPath = snapshotPath;
        BaselineWritten = baselineWritten;
    }

    /// <summary>Gets all detected changes, most severe first.</summary>
    public IReadOnlyList<ContractChange> Changes { get; }

    /// <summary>Gets the snapshot file path, when the report came from a file.</summary>
    public string? SnapshotPath { get; }

    /// <summary>Gets a value indicating whether the snapshot file was written during this run.</summary>
    public bool BaselineWritten { get; }

    /// <summary>Gets the breaking changes.</summary>
    public IEnumerable<ContractChange> Breaking => Changes.Where(c => c.Severity == ChangeSeverity.Breaking);

    /// <summary>Gets the additive changes.</summary>
    public IEnumerable<ContractChange> Additive => Changes.Where(c => c.Severity == ChangeSeverity.Additive);

    /// <summary>Gets a value indicating whether any change is breaking.</summary>
    public bool HasBreakingChanges => Breaking.Any();

    /// <summary>Renders the report as plain text suitable for test output or a terminal.</summary>
    /// <returns>The formatted report.</returns>
    public string Format()
    {
        var sb = new StringBuilder();
        if (BaselineWritten)
        {
            sb.Append("Snapshot written to ").Append(SnapshotPath).Append('\n');
        }

        if (Changes.Count == 0)
        {
            sb.Append("No contract changes.\n");
            return sb.ToString();
        }

        sb.Append(Breaking.Count()).Append(" breaking, ")
          .Append(Additive.Count()).Append(" additive, ")
          .Append(Changes.Count(c => c.Severity == ChangeSeverity.Info)).Append(" informational change(s)\n");
        foreach (var change in Changes)
        {
            var label = change.Severity switch
            {
                ChangeSeverity.Breaking => "BREAKING",
                ChangeSeverity.Additive => "additive",
                _ => "info",
            };
            sb.Append("  [").Append(label).Append("] ").Append(change.Path).Append(": ").Append(change.Message).Append('\n');
        }

        return sb.ToString();
    }
}

/// <summary>Thrown when a server introduces breaking contract changes.</summary>
public sealed class ContractViolationException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ContractViolationException"/> class.</summary>
    public ContractViolationException()
        : base("The MCP server contract has breaking changes.")
    {
        Report = new ContractReport([]);
    }

    /// <summary>Initializes a new instance of the <see cref="ContractViolationException"/> class.</summary>
    /// <param name="message">The error message.</param>
    public ContractViolationException(string message)
        : base(message)
    {
        Report = new ContractReport([]);
    }

    /// <summary>Initializes a new instance of the <see cref="ContractViolationException"/> class.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The cause.</param>
    public ContractViolationException(string message, Exception innerException)
        : base(message, innerException)
    {
        Report = new ContractReport([]);
    }

    /// <summary>Initializes a new instance of the <see cref="ContractViolationException"/> class.</summary>
    /// <param name="report">The failing report.</param>
    public ContractViolationException(ContractReport report)
        : base("The MCP server contract has breaking changes:\n" + report?.Format())
    {
        ArgumentNullException.ThrowIfNull(report);
        Report = report;
    }

    /// <summary>Gets the report that caused the failure.</summary>
    public ContractReport Report { get; }
}
