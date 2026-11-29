namespace DownKyi.Core.BiliApi.Zone;

public sealed class VideoZone
{
    private readonly List<ZoneAttr> _zones = new();

    public static VideoZone Current { get; } = new();

    public IReadOnlyList<ZoneAttr> Zones => _zones;

    private VideoZone()
    {
        _zones.Add(new ZoneAttr(1, "douga", "动画"));
        _zones.Add(new ZoneAttr(24, "mad", "MAD·AMV", 1));
        _zones.Add(new ZoneAttr(25, "mmd", "MMD·3D", 1));
        _zones.Add(new ZoneAttr(47, "voice", "短片·手书·配音", 1));
        _zones.Add(new ZoneAttr(210, "garage_kit", "手办·模玩", 1));
        _zones.Add(new ZoneAttr(86, "tokusatsu", "特摄", 1));
        _zones.Add(new ZoneAttr(253, "acgntalks", "动漫杂谈", 1));
        _zones.Add(new ZoneAttr(27, "other", "综合", 1));

        _zones.Add(new ZoneAttr(13, "anime", "番剧"));
        _zones.Add(new ZoneAttr(33, "serial", "连载动画", 13));
        _zones.Add(new ZoneAttr(32, "finish", "完结动画", 13));
        _zones.Add(new ZoneAttr(51, "information", "资讯", 13));
        _zones.Add(new ZoneAttr(152, "offical", "官方延伸", 13));

        _zones.Add(new ZoneAttr(167, "guochuang", "国创"));
        _zones.Add(new ZoneAttr(153, "chinese", "国产动画", 167));
        _zones.Add(new ZoneAttr(168, "original", "国产原创相关", 167));
        _zones.Add(new ZoneAttr(169, "puppetry", "布袋戏", 167));
        _zones.Add(new ZoneAttr(195, "motioncomic", "动态漫·广播剧", 167));
        _zones.Add(new ZoneAttr(170, "information", "资讯", 167));

        _zones.Add(new ZoneAttr(3, "music", "音乐"));
        _zones.Add(new ZoneAttr(28, "original", "原创音乐", 3));
        _zones.Add(new ZoneAttr(31, "cover", "翻唱", 3));
        _zones.Add(new ZoneAttr(59, "perform", "演奏", 3));
        _zones.Add(new ZoneAttr(30, "vocaloid", "VOCALOID·UTAU", 3));
        _zones.Add(new ZoneAttr(29, "live", "音乐现场", 3));
        _zones.Add(new ZoneAttr(193, "mv", "MV", 3));
        _zones.Add(new ZoneAttr(243, "commentary", "乐评盘点", 3));
        _zones.Add(new ZoneAttr(244, "tutorial", "音乐教学", 3));
        _zones.Add(new ZoneAttr(130, "other", "音乐综合", 3));

        _zones.Add(new ZoneAttr(129, "dance", "舞蹈"));
        _zones.Add(new ZoneAttr(20, "otaku", "宅舞", 129));
        _zones.Add(new ZoneAttr(198, "hiphop", "街舞", 129));
        _zones.Add(new ZoneAttr(199, "star", "明星舞蹈", 129));
        _zones.Add(new ZoneAttr(200, "china", "中国舞", 129));
        _zones.Add(new ZoneAttr(154, "three_d", "舞蹈综合", 129));
        _zones.Add(new ZoneAttr(156, "demo", "舞蹈教程", 129));

        _zones.Add(new ZoneAttr(4, "game", "游戏"));
        _zones.Add(new ZoneAttr(17, "stand_alone", "单机游戏", 4));
        _zones.Add(new ZoneAttr(171, "esports", "电子竞技", 4));
        _zones.Add(new ZoneAttr(172, "mobile", "手机游戏", 4));
        _zones.Add(new ZoneAttr(65, "online", "网络游戏", 4));
        _zones.Add(new ZoneAttr(173, "board", "桌游棋牌", 4));
        _zones.Add(new ZoneAttr(121, "gmv", "GMV", 4));
        _zones.Add(new ZoneAttr(136, "music", "音游", 4));
        _zones.Add(new ZoneAttr(19, "mugen", "Mugen", 4));

        _zones.Add(new ZoneAttr(36, "knowledge", "知识"));
        _zones.Add(new ZoneAttr(201, "science", "科学科普", 36));
        _zones.Add(new ZoneAttr(124, "social_science", "社科·法律·心理", 36));
        _zones.Add(new ZoneAttr(228, "humanity_history", "人文历史", 36));
        _zones.Add(new ZoneAttr(207, "business", "财经商业", 36));
        _zones.Add(new ZoneAttr(208, "campus", "校园学习", 36));
        _zones.Add(new ZoneAttr(209, "career", "职业职场", 36));
        _zones.Add(new ZoneAttr(229, "design", "设计·创意", 36));
        _zones.Add(new ZoneAttr(122, "skill", "野生技能协会", 36));

        _zones.Add(new ZoneAttr(188, "tech", "科技"));
        _zones.Add(new ZoneAttr(95, "digital", "数码", 188));
        _zones.Add(new ZoneAttr(230, "application", "软件应用", 188));
        _zones.Add(new ZoneAttr(231, "computer_tech", "计算机技术", 188));
        _zones.Add(new ZoneAttr(232, "industry", "科工机械", 188));
        _zones.Add(new ZoneAttr(233, "diy", "极客DIY", 188));

        _zones.Add(new ZoneAttr(234, "sports", "运动"));
        _zones.Add(new ZoneAttr(235, "basketball", "篮球", 234));
        _zones.Add(new ZoneAttr(249, "football", "足球", 234));
        _zones.Add(new ZoneAttr(164, "aerobics", "健身", 234));
        _zones.Add(new ZoneAttr(236, "athletic", "竞技体育", 234));
        _zones.Add(new ZoneAttr(237, "culture", "运动文化", 234));
        _zones.Add(new ZoneAttr(238, "comprehensive", "运动综合", 234));

        _zones.Add(new ZoneAttr(223, "car", "汽车"));
        _zones.Add(new ZoneAttr(245, "racing", "赛车", 223));
        _zones.Add(new ZoneAttr(246, "modifiedvehicle", "改装玩车", 223));
        _zones.Add(new ZoneAttr(247, "newenergyvehicle", "新能源车", 223));
        _zones.Add(new ZoneAttr(248, "touringcar", "房车", 223));
        _zones.Add(new ZoneAttr(240, "motorcycle", "摩托车", 223));
        _zones.Add(new ZoneAttr(227, "strategy", "购车攻略", 223));
        _zones.Add(new ZoneAttr(176, "life", "汽车生活", 223));

        _zones.Add(new ZoneAttr(160, "life", "生活"));
        _zones.Add(new ZoneAttr(138, "funny", "搞笑", 160));
        _zones.Add(new ZoneAttr(250, "travel", "Energy", 160));
        _zones.Add(new ZoneAttr(251, "rurallife", "三农", 160));
        _zones.Add(new ZoneAttr(239, "home", "家居房产", 160));
        _zones.Add(new ZoneAttr(161, "handmake", "手工", 160));
        _zones.Add(new ZoneAttr(162, "painting", "绘画", 160));
        _zones.Add(new ZoneAttr(21, "daily", "日常", 160));

        _zones.Add(new ZoneAttr(211, "food", "美食"));
        _zones.Add(new ZoneAttr(76, "make", "美食制作", 211));
        _zones.Add(new ZoneAttr(212, "detective", "美食侦探", 211));
        _zones.Add(new ZoneAttr(213, "measurement", "美食测评", 211));
        _zones.Add(new ZoneAttr(214, "rural", "田园美食", 211));
        _zones.Add(new ZoneAttr(215, "record", "美食记录", 211));

        _zones.Add(new ZoneAttr(217, "animal", "动物圈"));
        _zones.Add(new ZoneAttr(218, "cat", "喵星人", 217));
        _zones.Add(new ZoneAttr(219, "dog", "汪星人", 217));
        _zones.Add(new ZoneAttr(220, "panda", "大熊猫", 217));
        _zones.Add(new ZoneAttr(221, "wild_animal", "野生动物", 217));
        _zones.Add(new ZoneAttr(222, "reptiles", "爬宠", 217));
        _zones.Add(new ZoneAttr(75, "animal_composite", "动物综合", 217));

        _zones.Add(new ZoneAttr(119, "kichiku", "鬼畜"));
        _zones.Add(new ZoneAttr(22, "guide", "鬼畜调教", 119));
        _zones.Add(new ZoneAttr(26, "mad", "音MAD", 119));
        _zones.Add(new ZoneAttr(126, "manual_vocaloid", "人力VOCALOID", 119));
        _zones.Add(new ZoneAttr(216, "theatre", "鬼畜剧场", 119));
        _zones.Add(new ZoneAttr(127, "course", "教程演示", 119));

        _zones.Add(new ZoneAttr(155, "fashion", "时尚"));
        _zones.Add(new ZoneAttr(157, "makeup", "美妆护肤", 155));
        _zones.Add(new ZoneAttr(252, "cos", "仿妆cos", 155));
        _zones.Add(new ZoneAttr(158, "clothing", "穿搭", 155));
        _zones.Add(new ZoneAttr(159, "trend", "时尚潮流", 155));

        _zones.Add(new ZoneAttr(202, "information", "资讯"));
        _zones.Add(new ZoneAttr(203, "hotspot", "热点", 202));
        _zones.Add(new ZoneAttr(204, "global", "环球", 202));
        _zones.Add(new ZoneAttr(205, "social", "社会", 202));
        _zones.Add(new ZoneAttr(206, "multiple", "综合", 202));

        _zones.Add(new ZoneAttr(5, "ent", "娱乐"));
        _zones.Add(new ZoneAttr(71, "variety", "综艺", 5));
        _zones.Add(new ZoneAttr(241, "talker", "娱乐杂谈", 5));
        _zones.Add(new ZoneAttr(242, "fans", "粉丝创作", 5));
        _zones.Add(new ZoneAttr(137, "celebrity", "明星综合", 5));

        _zones.Add(new ZoneAttr(181, "cinephile", "影视"));
        _zones.Add(new ZoneAttr(182, "cinecism", "影视杂谈", 181));
        _zones.Add(new ZoneAttr(183, "montage", "影视剪辑", 181));
        _zones.Add(new ZoneAttr(85, "shortfilm", "小剧场", 181));
        _zones.Add(new ZoneAttr(184, "trailer_info", "预告·资讯", 181));

        _zones.Add(new ZoneAttr(177, "documentary", "纪录片"));
        _zones.Add(new ZoneAttr(37, "history", "人文·历史", 177));
        _zones.Add(new ZoneAttr(178, "science", "科学·探索·自然", 177));
        _zones.Add(new ZoneAttr(179, "military", "军事", 177));
        _zones.Add(new ZoneAttr(180, "travel", "社会·美食·旅行", 177));

        _zones.Add(new ZoneAttr(23, "movie", "电影"));
        _zones.Add(new ZoneAttr(147, "chinese", "华语电影", 23));
        _zones.Add(new ZoneAttr(145, "west", "欧美电影", 23));
        _zones.Add(new ZoneAttr(146, "japan", "日本电影", 23));
        _zones.Add(new ZoneAttr(83, "movie", "其他国家", 23));

        _zones.Add(new ZoneAttr(11, "tv", "电视剧"));
        _zones.Add(new ZoneAttr(185, "mainland", "国产剧", 11));
        _zones.Add(new ZoneAttr(187, "overseas", "海外剧", 11));
    }
}
