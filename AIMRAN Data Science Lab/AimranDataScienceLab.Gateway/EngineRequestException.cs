using System.Net;

namespace AimranDataScienceLab.Gateway;

/// <summary>
/// An engine refused a request or couldn't be reached. The message is written for the person using the lab.
/// </summary>
public sealed class EngineRequestException(string message, HttpStatusCode? status = null, Exception? inner = null)
    : HttpRequestException(message, inner, status);
