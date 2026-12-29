using System;

namespace JianYa.Core.Engine;

/// <summary>简压的错误分类，界面据此决定提示方式（如密码类错误会弹密码框重试）。</summary>
public enum JianYaErrorCode
{
    Unknown = 0,
    InvalidArgument,
    NotInitialized,
    EngineLoadFailed,
    Io,
    CannotOpenArchive,
    PasswordRequired,
    WrongPassword,
    OperationFailed,
    Internal,
}

/// <summary>
/// 引擎层抛出的统一异常。Message 直接面向用户（中文、无内部术语）。
/// </summary>
public sealed class JianYaException : Exception
{
    public JianYaException(JianYaErrorCode code, string message)
        : base(message)
    {
        Code = code;
    }

    public JianYaException(JianYaErrorCode code, string message, Exception innerException)
        : base(message, innerException)
    {
        Code = code;
    }

    public JianYaErrorCode Code { get; }
}