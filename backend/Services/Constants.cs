namespace MopTracker.Api.Services;

public enum ParseKind { Str, Int, Float, Date, Bit }

public sealed record FieldDef(string Column, string[] Aliases, ParseKind Kind);
public sealed record ZfgFieldDef(string Column, string SqlType, ParseKind Kind);

public static class Constants
{
    public static readonly Dictionary<string, string> AvatarMimeExt = new()
    {
        ["image/png"] = "png",
        ["image/jpeg"] = "jpg",
        ["image/jpg"] = "jpg",
        ["image/webp"] = "webp",
        ["image/gif"] = "gif",
    };
    public const int AvatarMaxBytes = 3 * 1024 * 1024;

    public static readonly (string Key, string Label)[] PenaltyPortalCols =
    [
        ("flipkart", "Flipkart"),
        ("myntra", "Myntra"),
        ("amazon", "Amazon"),
        ("snapdeal", "Snapdeal"),
        ("ajio", "Ajio"),
    ];
    public const int PenaltyVhRate = 250;
    public const int PenaltyKamRate = 250;
    public const int PenaltyGapTolerance = 15;

    // Excel upload header aliases (uppercased, whitespace/separators collapsed to one space).
    public static readonly Dictionary<string, string[]> MopDataHeaderAliases = new()
    {
        ["brand"] = ["BRAND"],
        ["portal"] = ["PORTAL"],
        ["code_type"] = ["CODE TYPE"],
        ["code"] = ["CODE"],
        ["sku_code"] = ["SKU CODE", "SKU", "SKUCODE"],
        ["mop"] = ["MOP", "MOP FOR MINIMUM OPERATING PRICE", "MINIMUM OPERATING PRICE"],
    };

    public static readonly string[] InventorySkuAliases = ["SKU CODE", "SKU", "SKUCODE", "MATERIAL"];

    public static readonly FieldDef[] InventoryFieldDefs =
    [
        new("inventory_type", ["INVENTORY TYPE", "TYPE"], ParseKind.Str),
        new("item_name", ["ITEM NAME", "ITEM", "PRODUCT NAME"], ParseKind.Str),
        new("shelf", ["SHELF"], ParseKind.Str),
        new("batch", ["BATCH"], ParseKind.Str),
        new("batch_status", ["BATCH STATUS"], ParseKind.Str),
        new("stock_on_hand", ["STOCK ON HAND", "SOH"], ParseKind.Int),
        new("available_atp", ["AVAILABLE ATP", "ATP"], ParseKind.Int),
        new("blocked_committed", ["BLOCKED COMMITTED", "BLOCKED/COMMITTED"], ParseKind.Int),
        new("not_found", ["NOT FOUND"], ParseKind.Int),
        new("cost", ["COST"], ParseKind.Float),
        new("color", ["COLOR", "COLOUR"], ParseKind.Str),
        new("brand", ["BRAND"], ParseKind.Str),
        new("source_updated_at", ["SOURCE UPDATED AT", "UPDATED AT", "LAST UPDATED"], ParseKind.Date),
        new("status", ["STATUS"], ParseKind.Str),
        new("inventory_allocation", ["INVENTORY ALLOCATION"], ParseKind.Bit),
        new("inventory_variance", ["INVENTORY VARIANCE"], ParseKind.Bit),
        new("stock_miskeeping", ["STOCK MISKEEPING"], ParseKind.Bit),
        new("image_url", ["IMAGE URL", "IMAGE"], ParseKind.Str),
        new("pendency_all_channels", ["PENDENCY ALL CHANNELS", "PENDENCY"], ParseKind.Int),
        new("total_inventory", ["TOTAL INVENTORY"], ParseKind.Int),
    ];

    public static readonly string[] LatestZfgSkuAliases = ["SKU", "MATERIAL"];

    public static readonly (string Seller, string Portal, string SubType, string VerticalHead, string Kam)[] SeedSellerMapping =
    [
        ("LIBERTY SHOES LIMITED", "amazon", "MP", "Naveen Satija", "Naveen Satija"),
        ("LIBERTY SHOES LIMITED", "snapdeal", "MP", "Naveen Satija", "Naveen Satija"),
        ("LIBERTY SHOES LIMITED", "myntra", "MP", "Naveen Satija", "Naveen Satija"),
        ("LIBERTY SHOES LIMITED", "flipkart", "MP", "Naveen Satija", "Naveen Satija"),
        ("Cocoblu Retail", "flipkart", "OR", "Vikas Punia", "Vikas Punia"),
        ("RetailNet", "flipkart", "OR", "Vikas Punia", "Vikas Punia"),
        ("HSAtlastradeFashion", "myntra", "OR", "Vikas Punia", "Vikas Punia"),
        ("XONIGHT E-Commerce", "flipkart", "OR", "Vikas Punia", "Vikas Punia"),
        ("Truecom Retail", "flipkart", "OR", "Vikas Punia", "Vikas Punia"),
    ];

    public static readonly ZfgFieldDef[] LatestZfgFieldDefs =
    [
        new("material", "VARCHAR(100)", ParseKind.Str),
        new("sku", "VARCHAR(100)", ParseKind.Str),
        new("hsn_code", "VARCHAR(50)", ParseKind.Str),
        new("brand", "NVARCHAR(200)", ParseKind.Str),
        new("deptt", "VARCHAR(100)", ParseKind.Str),
        new("class", "VARCHAR(100)", ParseKind.Str),
        new("subclass", "VARCHAR(100)", ParseKind.Str),
        new("cluster", "VARCHAR(100)", ParseKind.Str),
        new("artical", "VARCHAR(100)", ParseKind.Str),
        new("lq", "VARCHAR(50)", ParseKind.Str),
        new("color_ptn", "VARCHAR(100)", ParseKind.Str),
        new("ind", "VARCHAR(50)", ParseKind.Str),
        new("season", "VARCHAR(50)", ParseKind.Str),
        new("mrp", "FLOAT", ParseKind.Float),
        new("size", "VARCHAR(20)", ParseKind.Str),
        new("size_level", "VARCHAR(50)", ParseKind.Str),
        new("dist_mat", "VARCHAR(100)", ParseKind.Str),
        new("sap_indicator", "VARCHAR(50)", ParseKind.Str),
        new("technology", "NVARCHAR(200)", ParseKind.Str),
        new("os_technology", "NVARCHAR(200)", ParseKind.Str),
        new("cr_date", "DATETIME", ParseKind.Date),
        new("cr_day", "VARCHAR(20)", ParseKind.Str),
        new("ldate", "DATETIME", ParseKind.Date),
        new("sole", "VARCHAR(100)", ParseKind.Str),
        new("norm", "FLOAT", ParseKind.Float),
        new("sfg_norm", "FLOAT", ParseKind.Float),
        new("fg_stk_transit", "FLOAT", ParseKind.Float),
        new("wip", "FLOAT", ParseKind.Float),
        new("total_sale", "FLOAT", ParseKind.Float),
        new("qut_qty", "FLOAT", ParseKind.Float),
        new("avg_dly_sale", "FLOAT", ParseKind.Float),
        new("suggest_norm", "FLOAT", ParseKind.Float),
        new("pct_suggest_norm", "FLOAT", ParseKind.Float),
        new("transit", "FLOAT", ParseKind.Float),
        new("non_con_stk", "FLOAT", ParseKind.Float),
        new("requirement", "FLOAT", ParseKind.Float),
        new("bpr_pct", "FLOAT", ParseKind.Float),
        new("col", "VARCHAR(50)", ParseKind.Str),
        new("mto", "FLOAT", ParseKind.Float),
        new("mto_fg", "FLOAT", ParseKind.Float),
        new("col1", "VARCHAR(50)", ParseKind.Str),
        new("tot_pipe", "FLOAT", ParseKind.Float),
        new("sfg_req", "FLOAT", ParseKind.Float),
        new("req_pip", "FLOAT", ParseKind.Float),
        new("qut_req", "FLOAT", ParseKind.Float),
        new("exc_qut_req", "FLOAT", ParseKind.Float),
        new("ean_no", "VARCHAR(50)", ParseKind.Str),
        new("open_so_qt", "FLOAT", ParseKind.Float),
        new("other_fg_stock", "FLOAT", ParseKind.Float),
        new("other_sfg_stock", "FLOAT", ParseKind.Float),
        new("other_emb", "FLOAT", ParseKind.Float),
        new("upper_stock", "FLOAT", ParseKind.Float),
        new("sole_mat", "VARCHAR(100)", ParseKind.Str),
        new("heel_typ", "VARCHAR(100)", ParseKind.Str),
        new("heel_ht", "VARCHAR(50)", ParseKind.Str),
        new("insole_cus", "VARCHAR(100)", ParseKind.Str),
        new("midsole", "VARCHAR(100)", ParseKind.Str),
        new("shoe_ht", "VARCHAR(50)", ParseKind.Str),
        new("age_grp", "VARCHAR(50)", ParseKind.Str),
        new("lining", "VARCHAR(100)", ParseKind.Str),
        new("features_usp", "NVARCHAR(500)", ParseKind.Str),
        new("shoe_type", "VARCHAR(100)", ParseKind.Str),
        new("width_toe", "VARCHAR(100)", ParseKind.Str),
        new("pattern_ty", "VARCHAR(100)", ParseKind.Str),
        new("fastening", "VARCHAR(100)", ParseKind.Str),
        new("price_str", "VARCHAR(100)", ParseKind.Str),
        new("occassion", "VARCHAR(100)", ParseKind.Str),
    ];
}
