namespace SmartReader.AdversarialHarness;

public sealed class ProbeOutcome
{
    public string Name { get; set; } = "";

    public string Category { get; set; } = "";

    public string Status { get; set; } = "completed";

    public int? ExitCode { get; set; }

    public long ElapsedMilliseconds { get; set; }

    public string? ErrorType { get; set; }

    public string? ErrorMessage { get; set; }

    public Dictionary<string, object?> Details { get; set; } = new();
}

public sealed record ProbeCaseDefinition(
    string Name,
    string Category,
    int TimeoutMilliseconds,
    Func<Task<ProbeOutcome>> Run);
