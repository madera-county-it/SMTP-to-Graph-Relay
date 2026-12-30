namespace SmtpToGraphRelay.Graph;

/// <summary>Thrown when a message cannot be sent through Graph because of its size.</summary>
public sealed class MessageTooLargeException(string message) : Exception(message);
