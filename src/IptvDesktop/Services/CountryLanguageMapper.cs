namespace IptvDesktop.Services;

public static class CountryLanguageMapper
{
    static CountryLanguageMapper()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Resources", "country-language-map.json");
            if (!File.Exists(path)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Merge(doc.RootElement, "countries", CountryNames);
            Merge(doc.RootElement, "languages", CountryLanguages);
        }
        catch
        {
            // 扩展映射加载失败时使用内置表。
        }
    }

    private static void Merge(System.Text.Json.JsonElement root, string property, Dictionary<string, string> target)
    {
        if (!root.TryGetProperty(property, out var section)) return;
        foreach (var item in section.EnumerateObject())
        {
            var value = item.Value.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                target[item.Name] = value;
        }
    }

    private static readonly Dictionary<string, string> CountryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ad"] = "安道尔", ["ae"] = "阿联酋", ["af"] = "阿富汗", ["al"] = "阿尔巴尼亚", ["am"] = "亚美尼亚",
        ["ar"] = "阿根廷", ["at"] = "奥地利", ["au"] = "澳大利亚", ["az"] = "阿塞拜疆", ["ba"] = "波黑",
        ["bd"] = "孟加拉国", ["be"] = "比利时", ["bg"] = "保加利亚", ["bh"] = "巴林", ["br"] = "巴西",
        ["by"] = "白俄罗斯", ["ca"] = "加拿大", ["ch"] = "瑞士", ["cl"] = "智利", ["cn"] = "中国大陆地区",
        ["co"] = "哥伦比亚", ["cr"] = "哥斯达黎加", ["cu"] = "古巴", ["cy"] = "塞浦路斯", ["cz"] = "捷克",
        ["de"] = "德国", ["dk"] = "丹麦", ["do"] = "多米尼加", ["dz"] = "阿尔及利亚", ["ec"] = "厄瓜多尔",
        ["ee"] = "爱沙尼亚", ["eg"] = "埃及", ["es"] = "西班牙", ["fi"] = "芬兰", ["fr"] = "法国",
        ["gb"] = "英国", ["ge"] = "格鲁吉亚", ["gr"] = "希腊", ["gt"] = "危地马拉", ["hk"] = "中国香港",
        ["hn"] = "洪都拉斯", ["hr"] = "克罗地亚", ["hu"] = "匈牙利", ["id"] = "印度尼西亚", ["ie"] = "爱尔兰",
        ["il"] = "以色列", ["in"] = "印度", ["iq"] = "伊拉克", ["ir"] = "伊朗", ["is"] = "冰岛",
        ["it"] = "意大利", ["jo"] = "约旦", ["jp"] = "日本", ["ke"] = "肯尼亚", ["kg"] = "吉尔吉斯斯坦",
        ["kr"] = "韩国", ["kw"] = "科威特", ["kz"] = "哈萨克斯坦", ["lb"] = "黎巴嫩", ["lt"] = "立陶宛",
        ["lu"] = "卢森堡", ["lv"] = "拉脱维亚", ["ma"] = "摩洛哥", ["md"] = "摩尔多瓦", ["me"] = "黑山",
        ["mk"] = "北马其顿", ["mo"] = "中国澳门", ["mx"] = "墨西哥", ["my"] = "马来西亚", ["ng"] = "尼日利亚",
        ["ni"] = "尼加拉瓜", ["nl"] = "荷兰", ["no"] = "挪威", ["np"] = "尼泊尔", ["nz"] = "新西兰",
        ["pa"] = "巴拿马", ["pe"] = "秘鲁", ["ph"] = "菲律宾", ["pk"] = "巴基斯坦", ["pl"] = "波兰",
        ["pt"] = "葡萄牙", ["py"] = "巴拉圭", ["qa"] = "卡塔尔", ["ro"] = "罗马尼亚", ["rs"] = "塞尔维亚",
        ["ru"] = "俄罗斯", ["sa"] = "沙特阿拉伯", ["se"] = "瑞典", ["sg"] = "新加坡", ["si"] = "斯洛文尼亚",
        ["sk"] = "斯洛伐克", ["sl"] = "斯洛文尼亚", ["sv"] = "萨尔瓦多", ["th"] = "泰国", ["tn"] = "突尼斯",
        ["tr"] = "土耳其", ["tw"] = "中国台湾", ["ua"] = "乌克兰", ["ug"] = "乌干达", ["us"] = "美国",
        ["uy"] = "乌拉圭", ["uz"] = "乌兹别克斯坦", ["ve"] = "委内瑞拉", ["vn"] = "越南", ["za"] = "南非"
    };

    private static readonly Dictionary<string, string> CountryLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cn"] = "中文", ["hk"] = "粤语/中文", ["mo"] = "粤语/中文", ["tw"] = "中文",
        ["sg"] = "英语/中文", ["my"] = "马来语", ["jp"] = "日语", ["kr"] = "韩语",
        ["us"] = "英语", ["gb"] = "英语", ["ca"] = "英语", ["au"] = "英语", ["nz"] = "英语", ["ie"] = "英语",
        ["ru"] = "俄语", ["by"] = "俄语", ["ua"] = "乌克兰语", ["kz"] = "俄语", ["uz"] = "乌兹别克语",
        ["de"] = "德语", ["at"] = "德语", ["ch"] = "德语/法语", ["li"] = "德语",
        ["fr"] = "法语", ["be"] = "法语/荷兰语", ["lu"] = "法语", ["mc"] = "法语",
        ["es"] = "西班牙语", ["mx"] = "西班牙语", ["ar"] = "西班牙语", ["cl"] = "西班牙语", ["co"] = "西班牙语",
        ["pe"] = "西班牙语", ["ve"] = "西班牙语", ["uy"] = "西班牙语", ["py"] = "西班牙语", ["cr"] = "西班牙语",
        ["pt"] = "葡萄牙语", ["br"] = "葡萄牙语", ["it"] = "意大利语", ["nl"] = "荷兰语", ["se"] = "瑞典语",
        ["no"] = "挪威语", ["dk"] = "丹麦语", ["fi"] = "芬兰语", ["is"] = "冰岛语", ["pl"] = "波兰语",
        ["cz"] = "捷克语", ["sk"] = "斯洛伐克语", ["hu"] = "匈牙利语", ["ro"] = "罗马尼亚语", ["bg"] = "保加利亚语",
        ["gr"] = "希腊语", ["tr"] = "土耳其语", ["il"] = "希伯来语", ["ae"] = "阿拉伯语", ["sa"] = "阿拉伯语",
        ["eg"] = "阿拉伯语", ["ma"] = "阿拉伯语", ["dz"] = "阿拉伯语", ["tn"] = "阿拉伯语", ["iq"] = "阿拉伯语",
        ["jo"] = "阿拉伯语", ["kw"] = "阿拉伯语", ["lb"] = "阿拉伯语", ["qa"] = "阿拉伯语", ["ir"] = "波斯语",
        ["in"] = "印地语", ["bd"] = "孟加拉语", ["np"] = "尼泊尔语", ["pk"] = "乌尔都语", ["th"] = "泰语",
        ["vn"] = "越南语", ["id"] = "印尼语", ["ph"] = "菲律宾语", ["ge"] = "格鲁吉亚语", ["am"] = "亚美尼亚语",
        ["az"] = "阿塞拜疆语", ["et"] = "爱沙尼亚语", ["lv"] = "拉脱维亚语", ["lt"] = "立陶宛语",
        ["si"] = "斯洛文尼亚语", ["hr"] = "克罗地亚语", ["ba"] = "波斯尼亚语", ["rs"] = "塞尔维亚语", ["me"] = "黑山语"
    };

    private static readonly (string Keyword, string Language)[] LanguageKeywords =
    {
        ("粤语", "粤语"), ("cantonese", "粤语"), ("中文", "中文"), ("普通话", "中文"), ("chinese", "中文"),
        ("english", "英语"), ("英语", "英语"), ("日本語", "日语"), ("japanese", "日语"),
        ("한국어", "韩语"), ("korean", "韩语"), ("русский", "俄语"), ("russian", "俄语"),
        ("deutsch", "德语"), ("german", "德语"), ("français", "法语"), ("french", "法语"),
        ("español", "西班牙语"), ("spanish", "西班牙语"), ("italiano", "意大利语"), ("italian", "意大利语"),
        ("português", "葡萄牙语"), ("portuguese", "葡萄牙语"), ("العربية", "阿拉伯语"), ("arabic", "阿拉伯语"),
        ("türkçe", "土耳其语"), ("turkish", "土耳其语"), ("हिन्दी", "印地语"), ("hindi", "印地语"),
        ("ไทย", "泰语"), ("thai", "泰语"), ("vietnamese", "越南语"), ("tiếng việt", "越南语"),
        ("indonesian", "印尼语"), ("bahasa", "印尼语"), ("polski", "波兰语"), ("polish", "波兰语"),
        ("dutch", "荷兰语"), ("nederlands", "荷兰语")
    };

    public static (string Code, string Country, string Language) Map(
        IReadOnlyDictionary<string, string> attrs,
        string displayName)
    {
        var id = attrs.GetValueOrDefault("tvg-id", string.Empty);
        var explicitCountry = attrs.GetValueOrDefault("tvg-country", string.Empty);
        var explicitLanguage = attrs.GetValueOrDefault("tvg-language", string.Empty);

        var code = ExtractCountryCode(id, explicitCountry);
        var country = code.Length == 2 && CountryNames.TryGetValue(code, out var name)
            ? name
            : string.IsNullOrWhiteSpace(explicitCountry) ? "其他" : NormalizeCountryName(explicitCountry);

        var language = !string.IsNullOrWhiteSpace(explicitLanguage)
            ? NormalizeLanguage(explicitLanguage)
            : DetectLanguageFromName(displayName) ?? DetectLanguageFromCountry(code);

        return (code, country, language);
    }

    private static string ExtractCountryCode(string tvgId, string explicitCountry)
    {
        var candidate = explicitCountry.Trim();
        if (candidate.Length == 2)
            return candidate.ToLowerInvariant();

        var id = tvgId.Trim();
        var at = id.IndexOf('@');
        if (at >= 0)
            id = id[..at];

        var dot = id.LastIndexOf('.');
        if (dot >= 0 && dot + 3 == id.Length && id[(dot + 1)..].All(char.IsLetter))
            return id[(dot + 1)..].ToLowerInvariant();

        return string.Empty;
    }

    private static string NormalizeCountryName(string value)
    {
        var lowered = value.Trim().ToLowerInvariant();
        return lowered switch
        {
            "cn" or "china" or "中国" => "中国大陆地区",
            "united states" or "usa" or "u.s.a." => "美国",
            "united kingdom" or "uk" => "英国",
            "south korea" or "korea" => "韩国",
            "russia" => "俄罗斯",
            _ => CountryNames.TryGetValue(lowered, out var mapped) ? mapped : value.Trim()
        };
    }

    private static string NormalizeLanguage(string value)
    {
        var lowered = value.Trim().ToLowerInvariant();
        if (lowered.Length == 3 && lowered.All(char.IsLetter))
        {
            return lowered switch
            {
                "eng" => "英语", "chi" or "zho" or "cmn" => "中文", "jpn" => "日语", "kor" => "韩语",
                "rus" => "俄语", "deu" or "ger" => "德语", "fra" or "fre" => "法语", "spa" => "西班牙语",
                "ita" => "意大利语", "por" => "葡萄牙语", "ara" => "阿拉伯语", "tur" => "土耳其语",
                "hin" => "印地语", "tha" => "泰语", "vie" => "越南语", "ind" => "印尼语",
                _ => value.Trim()
            };
        }
        return DetectLanguageFromName(value) ?? value.Trim();
    }

    private static string? DetectLanguageFromName(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var lowered = text.ToLowerInvariant();
        foreach (var (keyword, language) in LanguageKeywords)
        {
            if (lowered.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return language;
        }
        return null;
    }

    private static string DetectLanguageFromCountry(string code) =>
        CountryLanguages.TryGetValue(code, out var language) ? language : "其他";
}
