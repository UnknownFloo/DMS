namespace Paperless.Api.Services;

// Simple result returned for one system readiness check.
public sealed record ReadinessCheck(string Name, string Status, string Message);
