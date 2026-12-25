using Microsoft.Extensions.AI;

namespace LlmRag.Core.Models;

/// <summary>要送給聊天模型的資料種類。</summary>
public enum DataKind { Case, Chat }

/// <summary>模型的類別。怎麼認定內部或外部還沒有決定，所以目前只有一種；決定之後在這裡增加。</summary>
public enum ModelTrust { Undetermined }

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
/// 目前照原有行為，還沒有討論的部分不放寬（見 docs/superpowers/specs/2026-12-25-two-workflows-design.md「待討論」）。
/// </summary>
public static class PersonalDataPolicy
{
    public static PersonalDataRule For(DataKind data, ModelTrust model) => (data, model) switch
    {
        (DataKind.Chat, ModelTrust.Undetermined) => PersonalDataRule.Unchanged,   // 待討論：聊天是否適用同樣規則
        _ => PersonalDataRule.Mask,
    };
}

/// <summary>送往模型的通道，以及這種資料必須遵守的個資規則。</summary>
public record ModelChannel(IChatClient Client, PersonalDataRule Rule);

/// <summary>
/// 送往聊天模型的唯一出口。聊天用戶端不另外註冊，所以要用模型就必須先說明資料種類，並同時拿到個資規則。
/// </summary>
public class ModelGateway(IChatClient client)
{
    public ModelTrust Trust => ModelTrust.Undetermined;

    public ModelChannel Open(DataKind data) => new(client, PersonalDataPolicy.For(data, Trust));
}
