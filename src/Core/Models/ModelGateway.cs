using Microsoft.Extensions.AI;

namespace LlmRag.Core.Models;

/// <summary>要送給聊天模型的資料種類。</summary>
public enum DataKind { Case, Chat }

/// <summary>模型在公司內或公司外執行。預設值是外部，忘了指定時才會套用較嚴格的規則。</summary>
public enum ModelTrust { External, Internal }

/// <summary>個資送出前的處理方式。</summary>
public enum PersonalDataRule
{
    /// <summary>來源標示的個資欄位不送，文字中認得出的個資遮蔽。</summary>
    Mask,
    /// <summary>不處理，原樣送出。</summary>
    Unchanged,
}

/// <summary>
/// 哪種模型可以收到哪些資料。要調整時只改這張表；沒有列出的組合一律遮蔽。
/// 決定與理由見 docs/superpowers/specs/2026-12-26-model-trust-design.md。
/// </summary>
public static class PersonalDataPolicy
{
    public static PersonalDataRule For(DataKind data, ModelTrust model) => (data, model) switch
    {
        (DataKind.Case or DataKind.Chat, ModelTrust.Internal) => PersonalDataRule.Unchanged,
        _ => PersonalDataRule.Mask,
    };
}

/// <summary>送往模型的通道，以及這種資料必須遵守的個資規則。</summary>
public record ModelChannel(IChatClient Client, PersonalDataRule Rule);

/// <summary>
/// 送往聊天模型的唯一出口。聊天用戶端不另外註冊，所以要用模型就必須先說明資料種類，並同時拿到個資規則。
/// </summary>
public class ModelGateway(IChatClient client, ModelTrust trust)
{
    /// <summary>這種資料送出前怎麼處理，供畫面說明。</summary>
    public PersonalDataRule Rule(DataKind data) => PersonalDataPolicy.For(data, trust);

    public ModelChannel Open(DataKind data) => new(client, Rule(data));
}
