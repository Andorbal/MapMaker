namespace Inventory;

public enum StockLevel { Out, Low, Normal }

public sealed class Warehouse
{
    public required string Code { get; init; }
    public string? Name { get; set; }
    public List<Bin> Bins { get; } = [];
    public Dictionary<string, int> Counts { get; set; } = [];
}

public sealed class Bin
{
    public int Number { get; set; }
    public StockLevel Level { get; set; }
    public Item? Item { get; set; }
    public Warehouse? Warehouse { get; set; }
}

public sealed class Item
{
    public required string Sku { get; init; }
    public decimal Weight { get; set; }
}

public sealed record WarehouseDto(string Code, string Name)
{
    public IReadOnlyList<BinDto> Bins { get; init; } = [];
    public IReadOnlyDictionary<string, int> Counts { get; init; } = new Dictionary<string, int>();
    public int BinCount { get; init; }
}

public sealed record BinDto(int Number, string Level, string? ItemSku, decimal? ItemWeight);
