namespace Parley.Core;

public class ParleyException : Exception
{
    public string Code { get; }

    public ParleyException(string message, string code, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }
}

public sealed class ParleyValidationException : ParleyException
{
    public ParleyValidationException(string message, string code = "validation_error", Exception? innerException = null)
        : base(message, code, innerException)
    {
    }
}

public sealed class ParleyNotFoundException : ParleyException
{
    public ParleyNotFoundException(string message, string code = "not_found", Exception? innerException = null)
        : base(message, code, innerException)
    {
    }
}

public sealed class ParleyConflictException : ParleyException
{
    public ParleyConflictException(string message, string code = "conflict", Exception? innerException = null)
        : base(message, code, innerException)
    {
    }
}
