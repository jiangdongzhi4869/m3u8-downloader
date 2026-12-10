namespace M3u8dl;

/// <summary>可以直接展示给用户的错误（参数、格式、加密方式不支持等）。</summary>
public sealed class UserError : Exception
{
    public UserError(string message) : base(message) { }
}

/// <summary>网络 / HTTP 层错误。Retryable 决定是否重试。</summary>
public sealed class FetchException : Exception
{
    public bool Retryable { get; }

    public FetchException(string message, bool retryable = true) : base(message)
    {
        Retryable = retryable;
    }
}
