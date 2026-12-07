using System.Text;
using System.Security.Cryptography;
using ChatGptBridge.Contracts;
namespace ChatGptBridge.Core;
internal sealed record TextBytes(string Text, Encoding Codec, byte[] Preamble, string Name)
{
    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static TextBytes Detect(byte[] prefix)
    {
        Encoding codec=new UTF8Encoding(false,true);byte[] preamble=[];string name="utf-8";
        if(prefix.AsSpan().StartsWith(new byte[]{0xff,0xfe,0,0}) || prefix.AsSpan().StartsWith(new byte[]{0,0,0xfe,0xff})) throw new FilePolicyException("UNSUPPORTED_ENCODING","UTF-32 is not supported.");
        if(prefix.AsSpan().StartsWith(new byte[]{0xef,0xbb,0xbf})) preamble=[0xef,0xbb,0xbf];
        else if(prefix.AsSpan().StartsWith(new byte[]{0xff,0xfe})) {codec=new UnicodeEncoding(false,true,true);preamble=[0xff,0xfe];name="utf-16le";}
        else if(prefix.AsSpan().StartsWith(new byte[]{0xfe,0xff})) {codec=new UnicodeEncoding(true,true,true);preamble=[0xfe,0xff];name="utf-16be";}
        return new("",codec,preamble,name);
    }
    public static TextBytes Decode(byte[] bytes)
    {
        var detected=Detect(bytes);
        try {var text=detected.Codec.GetString(bytes,detected.Preamble.Length,bytes.Length-detected.Preamble.Length);ValidateText(text);return detected with {Text=text};}
        catch(DecoderFallbackException) {throw new FilePolicyException("UNSUPPORTED_ENCODING","File is not strict UTF-8 or BOM-marked UTF-16 text.");}
    }
    internal static void ValidateText(ReadOnlySpan<char> text)
    {
        foreach(var c in text)
            if(char.IsControl(c) && c is not ('\t' or '\n' or '\r' or '\f'))
                throw new FilePolicyException("UNSUPPORTED_ENCODING","Content contains binary control characters.");
    }
    public byte[] Encode(string text)
    {
        ValidateText(text);
        try {if((long)Codec.GetByteCount(text)+Preamble.Length>BridgeProtocol.MaxWriteFileBytes) throw new FilePolicyException("FILE_TOO_LARGE","Maximum editable file size is 32 MiB; use replace_text to send only the change.");var encoded=Codec.GetBytes(text);return [..Preamble,..encoded];}
        catch(EncoderFallbackException) {throw new FilePolicyException("UNSUPPORTED_ENCODING","Content contains invalid text.");}
    }
}
