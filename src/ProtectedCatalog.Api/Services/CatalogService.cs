using System.Collections.Concurrent;

namespace ProtectedCatalog.Api.Services;

public sealed record CatalogItem(
    string Sku,
    string Name,
    string Category,
    decimal PriceBrl,
    int AvailableStock,
    string StoreRegion,
    DateTimeOffset UpdatedAtUtc);

public sealed class CatalogService
{
    private readonly ConcurrentDictionary<string, CatalogItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _timeProvider;

    public CatalogService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        Seed();
    }

    private void Seed()
    {
        var now = _timeProvider.GetUtcNow();
        CatalogItem[] initial =
        [
            new("RVC-ELEC-001", "Smart TV 55\" 4K Constante", "Eletrônicos", 2799.90m, 42, "SP-Capital", now),
            new("RVC-ELEC-002", "Notebook Pro 14\" 16GB", "Eletrônicos", 4599.00m, 19, "RJ-Sul", now),
            new("RVC-CASA-003", "Cafeteira Espresso Inox", "Casa & Cozinha", 649.50m, 85, "MG-BH", now),
            new("RVC-MODA-004", "Jaqueta Corta-Vento Urbana", "Moda", 289.90m, 130, "PR-Curitiba", now),
            new("RVC-MERC-005", "Café Especial Torra Média 1kg", "Mercado", 64.90m, 310, "SP-Interior", now)
        ];

        foreach (var item in initial)
        {
            _items[item.Sku] = item;
        }
    }

    public IReadOnlyList<CatalogItem> List(string? category = null, string? search = null)
    {
        IEnumerable<CatalogItem> query = _items.Values;

        if (!string.IsNullOrWhiteSpace(category))
        {
            query = query.Where(i => string.Equals(i.Category, category, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(i =>
                i.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                i.Sku.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        return query.OrderBy(i => i.Sku, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public CatalogItem? UpdatePrice(string sku, decimal newPriceBrl)
    {
        if (newPriceBrl <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newPriceBrl), "Price must be positive.");
        }

        if (!_items.TryGetValue(sku, out var existing))
        {
            return null;
        }

        var updated = existing with
        {
            PriceBrl = newPriceBrl,
            UpdatedAtUtc = _timeProvider.GetUtcNow()
        };
        _items[sku] = updated;
        return updated;
    }
}
