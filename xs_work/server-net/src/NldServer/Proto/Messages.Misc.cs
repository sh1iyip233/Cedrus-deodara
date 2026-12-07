#nullable enable
using NldServer.Net;

namespace NldServer.Proto;

public static partial class Messages
{
    public sealed record MusicBoxCollectReq(long Id, bool IsCollect);
    public sealed record AdultAuthReq(string Name, string IdCard);
    public sealed record BindFacebookReq(string FbAccount, string Token);
    public sealed record GmCommandReq(int Command, string[] Params);

    /// <summary>便捷构造 <c>mid=23 G_Clt_ItemList</c>（以 <c>(Id, Count)[]</c> 形式）。</summary>
    public static byte[] BuildMid23((long Id, long Count)[] items, long source, long sourceId = 0) =>
        BuildMid23(source, sourceId, items.Select(x => x.Id).ToArray(), items.Select(x => x.Count).ToArray());

    /// <summary><c>mid=61 Clt_G_BuyAlbum</c>：<c>f1 uint32 id</c>。</summary>
    public static long ParseBuyAlbum(byte[] body) => ParseFirstUInt(body);

    /// <summary><c>mid=153 Clt_G_ActorMusicBoxCollect</c>：<c>f1 uint32 id</c>、<c>f2 bool is_collect</c>。</summary>
    public static MusicBoxCollectReq ParseMusicBoxCollect(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), Number(f, 2) != 0);
    }

    /// <summary><c>mid=152 G_Clt_ActorMusicBox</c>：<c>f1 repeated uint32 collection_list</c>（packed）。</summary>
    public static byte[] BuildMid152MusicBox(IEnumerable<long> collectionIds)
    {
        var list = collectionIds.Where(id => id > 0).Select(id => (ulong)id).ToArray();
        return list.Length > 0 ? Wire.Ld(1, Wire.Pack(list)) : [];
    }

    /// <summary>解析 <c>mid=152 G_Clt_ActorMusicBox</c>。</summary>
    public static long[] ParseMid152MusicBox(byte[] body)
    {
        var ids = new List<long>();
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number != 1) continue;
            if (f.Type == 2) ids.AddRange(Wire.Unpack(f.Bytes).Select(v => unchecked((long)v)));
            else if (f.Type == 0) ids.Add(unchecked((long)f.NumberValue));
        }
        return ids.ToArray();
    }

    /// <summary><c>mid=158 Clt_G_CharacterCollectReward</c>：<c>f1 uint32 faction</c>。</summary>
    public static long ParseCharacterCollectReward(byte[] body) => ParseFirstUInt(body);

    /// <summary><c>mid=30 Clt_G_GiftCode</c> / <c>mid=141 Clt_G_PhxhGiftCode</c>：<c>f1 string code</c>。</summary>
    public static string ParseGiftCode(byte[] body) => ParseFirstString(body);

    /// <summary><c>mid=66 Clt_G_StringCheck</c>：<c>f1 string content</c>。</summary>
    public static string ParseStringCheck(byte[] body) => ParseFirstString(body);

    /// <summary><c>mid=62 Clt_G_AdultAuth</c>：<c>f1 string name</c>、<c>f2 string id</c>。</summary>
    public static AdultAuthReq ParseAdultAuth(byte[] body)
    {
        string name = "", id = "";
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Type != 2) continue;
                if (f.Number == 1) name = Utf8.DecodeReplace(f.Bytes);
                else if (f.Number == 2) id = Utf8.DecodeReplace(f.Bytes);
            }
        }
        catch (FormatException) { }
        return new(name, id);
    }

    /// <summary><c>mid=156 Clt_G_BindFacebook</c>：<c>f1 string fb_account</c>、<c>f2 string token</c>。</summary>
    public static BindFacebookReq ParseBindFacebook(byte[] body)
    {
        string fb = "", token = "";
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Type != 2) continue;
                if (f.Number == 1) fb = Utf8.DecodeReplace(f.Bytes);
                else if (f.Number == 2) token = Utf8.DecodeReplace(f.Bytes);
            }
        }
        catch (FormatException) { }
        return new(fb, token);
    }

    /// <summary><c>mid=189 Clt_G_GmCommand</c>：<c>f1 CltCommand command</c>、<c>f2 repeated string params</c>。</summary>
    public static GmCommandReq ParseGmCommand(byte[] body)
    {
        var cmd = 0;
        var args = new List<string>();
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Number == 1 && f.Type == 0) cmd = unchecked((int)f.NumberValue);
                else if (f.Number == 2 && f.Type == 2) args.Add(Utf8.DecodeReplace(f.Bytes));
            }
        }
        catch (FormatException) { }
        return new(cmd, args.ToArray());
    }

    private static string ParseFirstString(byte[] body)
    {
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Number == 1 && f.Type == 2)
                    return Utf8.DecodeReplace(f.Bytes);
            }
        }
        catch (FormatException) { }
        return "";
    }
}
