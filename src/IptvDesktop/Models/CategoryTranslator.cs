namespace IptvDesktop.Models;

public static class CategoryTranslator
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["general"] = "综合",
        ["news"] = "新闻",
        ["news/talk"] = "新闻访谈",
        ["sports"] = "体育",
        ["sport"] = "体育",
        ["movies"] = "电影",
        ["movie"] = "电影",
        ["entertainment"] = "娱乐",
        ["music"] = "音乐",
        ["kids"] = "少儿",
        ["children"] = "少儿",
        ["family"] = "家庭",
        ["documentary"] = "纪录片",
        ["doc"] = "纪录片",
        ["education"] = "教育",
        ["educational"] = "教育",
        ["lifestyle"] = "生活",
        ["life"] = "生活",
        ["culture"] = "文化",
        ["religion"] = "宗教",
        ["religious"] = "宗教",
        ["outdoor"] = "户外",
        ["shop"] = "购物",
        ["shopping"] = "购物",
        ["business"] = "财经",
        ["finance"] = "财经",
        ["technology"] = "科技",
        ["tech"] = "科技",
        ["science"] = "科学",
        ["travel"] = "旅游",
        ["food"] = "美食",
        ["nature"] = "自然",
        ["comedy"] = "喜剧",
        ["classic"] = "经典",
        ["cinema"] = "影院",
        ["cooking"] = "烹饪",
        ["interactive"] = "互动",
        ["legislative"] = "立法",
        ["public"] = "公共",
        ["relax"] = "休闲",
        ["health"] = "健康",
        ["animals"] = "动物",
        ["drama"] = "戏剧",
        ["action"] = "动作",
        ["horror"] = "惊悚",
        ["romance"] = "爱情",
        ["anime"] = "动漫",
        ["animation"] = "动漫",
        ["cartoons"] = "卡通",
        ["cartoon"] = "卡通",
        ["game"] = "游戏",
        ["games"] = "游戏",
        ["gambling"] = "博彩",
        ["politics"] = "政治",
        ["legal"] = "法律",
        ["medical"] = "医疗",
        ["auto"] = "汽车",
        ["real estate"] = "房地产",
        ["weather"] = "天气",
        ["local"] = "本地",
        ["regional"] = "地区",
        ["international"] = "国际",
        ["national"] = "国家",
        ["community"] = "社区",
        ["ethnic"] = "民族",
        ["series"] = "剧集",
        ["tv shows"] = "电视剧",
        ["reality"] = "真人秀",
        ["talk"] = "访谈",
        ["talk show"] = "脱口秀",
        ["variety"] = "综艺",
        ["soap"] = "肥皂剧",
        ["game show"] = "游戏节目",
        ["adult"] = "成人",
        ["xxx"] = "成人",
        ["other"] = "其他",
        ["unknown"] = "未分类",
        ["undefined"] = "未分类",
        ["未分类"] = "未分类"
    };

    public static string Translate(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
            return "未分类";
        var value = category.Trim();
        return Map.TryGetValue(value, out var translated) ? translated : value;
    }

    public static string TranslateAll(IEnumerable<string> categories) =>
        string.Join(" / ", categories.Select(Translate));
}
