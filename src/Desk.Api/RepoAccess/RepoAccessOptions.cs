namespace Desk.Api.RepoAccess;

/// <summary><c>owner/name</c> of the private repo the badge links to, and of the public intake repo (ADR-0035).</summary>
public sealed record RepoAccessOptions(string Repository, string IntakeRepository);
