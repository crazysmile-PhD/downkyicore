namespace DownKyi.Application.FileName;

public enum FileNamePart
{
    None = 0,

    Order = 1,
    Section,
    MainTitle,
    PageTitle,
    VideoZone,
    AudioQuality,
    VideoQuality,
    VideoCodec,

    VideoPublishTime,

    Avid,
    Bvid,
    Cid,

    UpMid,
    UpName,
    CollectionOrMainTitle,

    Slash = 100,

    Underscore = 101,
    Hyphen,
    Plus,
    Comma,
    Period,
    And,
    Number,
    OpenParen,
    CloseParen,
    OpenBracket,
    CloseBracket,
    OpenBrace,
    CloseBrace,
    Blank,
}
