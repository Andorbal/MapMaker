// Hand-written part of Mappings. MapMaker created this file once; it only ever appends
// stubs for newly configured hooks to it. The generated part is in Mappings.g.cs.
#nullable enable

using System;
using System.Linq.Expressions;

namespace Inventory.Mapping;

static partial class Mappings
{
    /// <summary>Produces the value of WarehouseDto.Name.</summary>
    private static partial string MapWarehouseDtoName(Warehouse source) =>
        source.Name ?? source.Code;

    /// <summary>Expression producing WarehouseDto.Name in projections; it must be translatable by the query provider.</summary>
    private static partial Expression<Func<Warehouse, string>> ProjectWarehouseDtoName() =>
        source => source.Name ?? source.Code;
}
