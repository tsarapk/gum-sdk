using GUM.SDK.Internal;

namespace GUM.SDK;

public sealed partial class GUMClient
{
    private const string ResourcesPath = "api/resources";

    /// <summary>Ресурсы игры (gold, gems, xp …), настроенные в панели.</summary>
    public async Task<IReadOnlyList<ResourceInfo>?> GetResources(CancellationToken cancellationToken = default) =>
        await Call<List<ResourceInfo>>(HttpMethod.Get, ResourcesPath, null, cancellationToken).ConfigureAwait(false);

    /// <summary>Баланс ресурса, например "gold"; null — ошибка (LastError).</summary>
    public async Task<decimal?> GetBalance(string code, CancellationToken cancellationToken = default) =>
        (await Call<BalanceWire>(HttpMethod.Get, $"{ResourcesPath}/{GUMHttp.Segment(code)}/balance", null,
            cancellationToken).ConfigureAwait(false))?.Amount;

    /// <summary>Все балансы игрока: код ресурса → сумма.</summary>
    public async Task<IReadOnlyDictionary<string, decimal>?> GetBalances(CancellationToken cancellationToken = default) =>
        (await Call<List<BalanceWire>>(HttpMethod.Get, $"{ResourcesPath}/balances", null, cancellationToken)
            .ConfigureAwait(false))?.ToDictionary(b => b.Code, b => b.Amount);

    /// <summary>
    /// Тратит ресурс (покупка), если правила ресурса в панели разрешают игроку тратить его. При нехватке —
    /// false и LastError insufficient_funds. referenceId защищает от двойного списания при повторе
    /// (например, "buy:sword:{покупка}"): повтор с тем же referenceId баланс не изменит.
    /// Выдать ресурс игрок сам не может — это делают правила шаблона комнаты (свойство-ресурс) или backend игры.
    /// </summary>
    public async Task<bool> Spend(string code, decimal amount, string? reason = null, string? referenceId = null,
        CancellationToken cancellationToken = default) =>
        await Call<BalanceWire>(HttpMethod.Post, $"{ResourcesPath}/{GUMHttp.Segment(code)}/debit",
            new { amount, reason, referenceId }, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>История операций ресурса, новые первыми (pageSize до 100).</summary>
    public async Task<IReadOnlyList<ResourceTransaction>?> GetHistory(string code, int page = 1, int pageSize = 20,
        CancellationToken cancellationToken = default) =>
        (await Call<PageWire<ResourceTransaction>>(HttpMethod.Get,
            GUMHttp.Query($"{ResourcesPath}/{GUMHttp.Segment(code)}/transactions", ("page", page),
                ("pageSize", pageSize)), null, cancellationToken).ConfigureAwait(false))?.Items;
}
