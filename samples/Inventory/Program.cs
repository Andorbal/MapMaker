using Inventory;
using Inventory.Mapping;

var warehouse = new Warehouse { Code = "W1", Counts = { ["pen"] = 3 } };
warehouse.Bins.Add(new Bin { Number = 1, Level = StockLevel.Low, Item = new Item { Sku = "PEN", Weight = 0.1m } });
warehouse.Bins.Add(new Bin { Number = 2, Level = StockLevel.Out });

var dto = warehouse.ToWarehouseDto();
Console.WriteLine(dto);
Console.WriteLine(string.Join(", ", dto.Bins));
Console.WriteLine(Mappings.WarehouseDtoProjection);
