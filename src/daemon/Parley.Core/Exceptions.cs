namespace Parley.Core;

public class ParleyException(string message, string code, Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;
}

public sealed class ParleyValidationException(string message, string code = "validation_error", Exception? innerException = null) : ParleyException(message, code, innerException);

public sealed class ParleyNotFoundException(string message, string code = "not_found", Exception? innerException = null) : ParleyException(message, code, innerException);

public sealed class ParleyConflictException(string message, string code = "conflict", Exception? innerException = null) : ParleyException(message, code, innerException);
