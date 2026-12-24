using LlmRag.Core.Data;

namespace LlmRag.Core;

/// <summary>做這個動作的人。Login 是空的代表身分沒有經過登入驗證。</summary>
public record Actor(string Name, string Login = "")
{
    public bool Verified => Login.Length > 0;

    public SystemEvent Event(string action, string target, string detail = "") =>
        new() { ActorName = Name, ActorLogin = Login, Action = action, Target = target, Detail = detail };
}
