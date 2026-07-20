namespace RuntimeLens.Dashboard.Localization;

public static class DashboardLocalization
{
    private static readonly Dictionary<string, Dictionary<string, string>> Translations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AppTitle"] = "RuntimeLens Observability Platform",
            ["Overview"] = "Overview",
            ["TotalTraces"] = "Total Traces",
            ["AvgLatency"] = "Avg Latency",
            ["ActiveAlerts"] = "Active Alerts",
            ["MemoryAllocated"] = "Memory Allocated",
            ["SearchPlaceholder"] = "Search by operation, trace ID, category, tags...",
            ["SearchBtn"] = "Search",
            ["CapturedTraces"] = "Captured Execution Traces",
            ["Refresh"] = "Refresh",
            ["AutoRefresh"] = "Auto Refresh",
            ["Off"] = "Off",
            ["ExportJson"] = "Export JSON",
            ["ExportCsv"] = "Export CSV",
            ["OnlySlow"] = "🐢 Slow Only",
            ["ShowAll"] = "All Traces",
            ["SortBy"] = "Sort By",
            ["SortDate"] = "Date & Time",
            ["SortDuration"] = "Duration",
            ["SortMemory"] = "Memory Usage",
            ["ColTraceId"] = "Trace ID",
            ["ColOperation"] = "Operation Name",
            ["ColCategory"] = "Category",
            ["ColDuration"] = "Duration",
            ["ColMemory"] = "Memory",
            ["ColDate"] = "Date & Time",
            ["ColStatus"] = "Status",
            ["StatusOk"] = "Success",
            ["StatusErr"] = "Error",
            ["Page"] = "Page",
            ["Of"] = "of",
            ["ItemsPerPage"] = "Per Page",
            ["Showing"] = "Showing",
            ["To"] = "to",
            ["Entries"] = "entries",
            ["Prev"] = "Previous",
            ["Next"] = "Next",
            ["NoTracesFound"] = "No matching execution traces found.",
            ["TraceDetails"] = "Execution Trace Details",
            ["CallTree"] = "Call Tree Hierarchy",
            ["FlameGraph"] = "Flame Graph Representation",
            ["Tags"] = "Tags & Metadata",
            ["Close"] = "Close",
            ["Logs"] = "Captured Logs",
            ["ExceptionDetails"] = "Exception Details",
            ["TabOverview"] = "Overview",
            ["TabCallTree"] = "Call Tree",
            ["TabFlameGraph"] = "Flame Graph",
            ["TabTags"] = "Tags & Metadata",
            ["TabLogs"] = "Logs & Exceptions",
            ["CopiedToClipboard"] = "Copied to clipboard!",
            ["LiveConnected"] = "Live Connected",
            ["Disconnected"] = "Disconnected"
        },
        ["tr"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AppTitle"] = "RuntimeLens İzlenebilirlik Platformu",
            ["Overview"] = "Genel Bakış",
            ["TotalTraces"] = "Toplam İzleme",
            ["AvgLatency"] = "Ortalama Gecikme",
            ["ActiveAlerts"] = "Aktif Uyarılar",
            ["MemoryAllocated"] = "Ayrılan Bellek",
            ["SearchPlaceholder"] = "İşlem adı, izleme kimliği, kategori veya etiket ara...",
            ["SearchBtn"] = "Ara",
            ["CapturedTraces"] = "Yakalanan Çalışma Zamanı İzlemeleri",
            ["Refresh"] = "Yenile",
            ["AutoRefresh"] = "Otomatik Yenileme",
            ["Off"] = "Kapalı",
            ["ExportJson"] = "JSON Dışa Aktar",
            ["ExportCsv"] = "CSV Dışa Aktar",
            ["OnlySlow"] = "🐢 Sadece Yavaşlar",
            ["ShowAll"] = "Tüm İzlemeler",
            ["SortBy"] = "Sıralama",
            ["SortDate"] = "Tarih ve Saat",
            ["SortDuration"] = "Süre / Gecikme",
            ["SortMemory"] = "Bellek Kullanımı",
            ["ColTraceId"] = "İzleme Kimliği",
            ["ColOperation"] = "İşlem Adı",
            ["ColCategory"] = "Kategori",
            ["ColDuration"] = "Süre",
            ["ColMemory"] = "Bellek",
            ["ColDate"] = "Tarih & Saat",
            ["ColStatus"] = "Durum",
            ["StatusOk"] = "Başarılı",
            ["StatusErr"] = "Hata",
            ["Page"] = "Sayfa",
            ["Of"] = "/",
            ["ItemsPerPage"] = "Sayfa Başına",
            ["Showing"] = "Gösterilen",
            ["To"] = "-",
            ["Entries"] = "kayıt",
            ["Prev"] = "Önceki",
            ["Next"] = "Sonraki",
            ["NoTracesFound"] = "Kriterlere uygun izleme verisi bulunamadı.",
            ["TraceDetails"] = "Çalışma Zamanı İzleme Detayları",
            ["CallTree"] = "Çağrı Ağacı Hiyerarşisi",
            ["FlameGraph"] = "Alev Grafiği Görünümü",
            ["Tags"] = "Etiketler ve Metadatalar",
            ["Close"] = "Kapat",
            ["Logs"] = "Yakalanan Loglar",
            ["ExceptionDetails"] = "Hata Detayları",
            ["TabOverview"] = "Genel Detaylar",
            ["TabCallTree"] = "Çağrı Ağacı",
            ["TabFlameGraph"] = "Alev Grafiği",
            ["TabTags"] = "Etiketler & Metadata",
            ["TabLogs"] = "Loglar & Hatalar",
            ["CopiedToClipboard"] = "Panoya kopyalandı!",
            ["LiveConnected"] = "Canlı Bağlandı",
            ["Disconnected"] = "Bağlantı Kesildi"
        }
    };

    public static string Get(string key, string lang = "en")
    {
        var targetLang = Translations.ContainsKey(lang) ? lang : "en";
        if (Translations[targetLang].TryGetValue(key, out var val))
        {
            return val;
        }
        return key;
    }

    public static Dictionary<string, string> GetAll(string lang = "en")
    {
        var targetLang = Translations.ContainsKey(lang) ? lang : "en";
        return Translations[targetLang];
    }
}
