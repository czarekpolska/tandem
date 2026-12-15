using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Tandem.AirPlay;

/// <summary>
/// AES-128 w trybie CTR jako ciągły strumień (obraz z iPhone'a i parowanie). Klucz strumienia płynie przez
/// kolejne pakiety – resztka bloku z jednego pakietu jest używana na początku następnego.
/// </summary>
public sealed class AesCtrStream : IDisposable
{
    private readonly ICryptoTransform _encryptor;
    private readonly byte[] _counter = new byte[16];
    private readonly byte[] _keystream = new byte[16];
    private int _used = 16;
    private readonly Aes _aes;

    public AesCtrStream(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        _aes = Aes.Create();
        _aes.Key = key[..16].ToArray();
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _encryptor = _aes.CreateEncryptor();
        iv[..16].CopyTo(_counter);
    }

    /// <summary>Szyfruje albo odszyfrowuje (to ta sama operacja) w miejscu.</summary>
    public void Process(Span<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (_used == 16)
            {
                _encryptor.TransformBlock(_counter, 0, 16, _keystream, 0);
                for (int j = 15; j >= 0 && ++_counter[j] == 0; j--) { }
                _used = 0;
            }
            data[i] ^= _keystream[_used++];
        }
    }

    public void Dispose()
    {
        _encryptor.Dispose();
        _aes.Dispose();
    }
}

/// <summary>
/// FairPlay – zabezpieczenie klucza strumienia. Wersja 3 (starsze iOS): stałe odpowiedzi i zaciemniony algorytm
/// „playfair” w TandemCam.dll (C, z projektu UxPlay). Wersja 2 (nowsze iOS): przeniesiona do C# z UxPlay
/// (lib/fairplay_v2, LGPL-2.1, Omar Roth 2026).
/// </summary>
public sealed class FairPlay
{
    // Wygenerowane z UxPlay lib/fairplay_playfair.c (reply_message).
    private static readonly byte[][] ReplyMessages =
    [
        Convert.FromHexString("46504c59030102000000008202000f9f3f9e0a2521dbdf312ab2bfb29e8d232b6376a8c818701d22ae93d82737feaf9db4fdf41c2dba9d1f49caaabf6591ac1f7bc6f7e0663d21afe01565953eab81f418ceed095adb7c3d0e254909a79831d49c3982973434facb42c63a1cd911a6fe941a8a6d4a743b46c3a7649e44c78955e49d8155009549c4e2f7a3f6d5ba"),
        Convert.FromHexString("46504c5903010200000000820201cf32a25714b2524f8aa0ad7af164e37bcf4424e200047efc0ad67afcd95ded1c2730bb591b962ed63a9c4ded88ba8fc78de64d91ccfd5c7b56da88e31f5cceafc7431995a01665a54e1939d25b94db64b9e45d8d063e1e6af07e9656162b0efa404275ea5a44d9591c7256b9fbe6513898b80227721988571650942ad946688a"),
        Convert.FromHexString("46504c5903010200000000820202c169a352eeed35b18cdd9c58d64f16c1519a89eb5317bd0d4336cd68f638ff9d016a5b52b7fa9216b2b65482c78444118121a2c7fed83db7119e9182aad7d18c7063e2a457555910af9e0efc76347d164043807f581ee4fbe42ca9dedc1b5eb2a3aa3d2ecd59e7eee70b3629f22afd161d877353ddb99adc8e07006e56f850ce"),
        Convert.FromHexString("46504c59030102000000008202039001e1727e0f57f9f5880db104a6257a23f5cfff1abbe1e93045251afb97eb9fc0011ebe0f3a81df5b691d76acb2f7a5c708e3d328f56bb39dbde5f29c8a17f481487e3ae863c678325422e6f78e166d18aa7fd636258bce28726f661f738893ce44311e4be6c0535193e5ef72e8686233729c227d820c999445d89246c8c359"),
    ];

    private static readonly byte[] FpHeader = [0x46, 0x50, 0x4c, 0x59, 0x03, 0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x14];

    private int _version;
    private readonly byte[] _keyMessage = new byte[164];
    private bool _hasKeyMessage;
    private FairPlayV2? _v2;

    /// <summary>fp-setup: 16 bajtów → 142 (krok 1) albo 164 → 32 (krok 2). Null = nie umiemy.</summary>
    public byte[]? Setup(byte[] request)
    {
        if (request.Length == 16)
        {
            _hasKeyMessage = false;
            _v2 = null;
            if (request[4] == 0x02)
            {
                _v2 = new FairPlayV2();
                var reply = _v2.Setup(request);
                _version = reply is null ? 0 : 2;
                return reply;
            }
            if (request[4] != 0x03 || request[14] >= 4) return null;
            _version = 3;
            return (byte[])ReplyMessages[request[14]].Clone();
        }
        if (request.Length == 164)
        {
            if (request[4] == 0x02 && _version == 2 && _v2 is not null) return _v2.Handshake(request);
            if (request[4] != 0x03 || request[12] >= 4) return null;
            _version = 3;
            request.CopyTo(_keyMessage, 0);
            _hasKeyMessage = true;
            var reply3 = new byte[32];
            FpHeader.CopyTo(reply3, 0);
            Array.Copy(request, 144, reply3, 12, 20);
            return reply3;
        }
        return null;
    }

    /// <summary>„ekey” z SETUP (72 bajty) → klucz AES (16 bajtów). Null = nie udało się.</summary>
    public byte[]? DecryptKey(byte[] encryptedKey)
    {
        if (encryptedKey.Length != 72) return null;
        if (_version == 2 && _v2 is not null) return _v2.DecryptKey(encryptedKey);
        if (_version != 3 || !_hasKeyMessage) return null;
        var key = new byte[16];
        return Playfair(_keyMessage, encryptedKey, key) == 0 ? key : null;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PlayfairFn(byte[] keyMessage, byte[] encryptedKey, byte[] keyOut);

    private static int Playfair(byte[] message, byte[] encryptedKey, byte[] keyOut)
    {
        var lib = NativeTandem.Library;
        if (lib == IntPtr.Zero || !NativeLibrary.TryGetExport(lib, "TandemAirPlay_Playfair", out var fn)) return -1;
        return Marshal.GetDelegateForFunctionPointer<PlayfairFn>(fn)(message, encryptedKey, keyOut);
    }
}

/// <summary>TandemCam.dll – kamera, dekoder H.264 i FairPlay. Ładowana raz (ten sam uchwyt, co dla kamery).</summary>
public static class NativeTandem
{
    private static IntPtr _library;
    private static bool _tried;

    public static IntPtr Library
    {
        get
        {
            if (_tried) return _library;
            _tried = true;
            var path = VirtualCamera.RegisteredDllPath();
            if (path is null || !File.Exists(path))
            {
                var local = Path.Combine(AppContext.BaseDirectory, "TandemCam.dll");
                path = File.Exists(local) ? local : null;
            }
            if (path is not null) NativeLibrary.TryLoad(path, out _library);
            return _library;
        }
    }

    /// <summary>Czy DLL jest na tyle nowa, że ma klonowanie ekranu (FairPlay i dekoder do okna).</summary>
    public static bool HasAirPlay =>
        Library != IntPtr.Zero && NativeLibrary.TryGetExport(Library, "TandemAirPlay_Playfair", out _)
        && NativeLibrary.TryGetExport(Library, "TandemCam_DecoderDecodeBgra", out _);
}

/// <summary>FairPlay „selector 2” (nowsze iOS) – przeniesione z UxPlay lib/fairplay_v2/fairplay_v2.c.</summary>
public sealed class FairPlayV2
{
    // Tablice wygenerowane z UxPlay lib/fairplay_v2/fairplay_v2.c.
    private static readonly byte[] SBox = Convert.FromHexString(
        "637c777bf26b6fc53001672bfed7ab76ca82c97dfa5947f0add4a2af9ca472c0b7fd9326363ff7cc34a5e5f171d8311504c723c31896059a071280e2eb27b27509832c1a1b6e5aa0523bd6b329e32f8453d100ed20fcb15b6acbbe394a4c58cfd0efaafb434d338545f9027f503c9fa851a3408f929d38f5bcb6da2110fff3d2cd0c13ec5f974417c4a77e3d645d197360814fdc222a908846eeb814de5e0bdbe0323a0a4906245cc2d3ac629195e479e7c8376d8dd54ea96c56f4ea657aae08ba78252e1ca6b4c6e8dd741f4bbd8b8a703eb5664803f60e613557b986c11d9ee1f8981169d98e949b1e87e9ce5528df8ca1890dbfe6426841992d0fb054bb16");

    private static readonly byte[][] InputMasks =
    [
        Convert.FromHexString("00000000000000000000000000000000"),
        Convert.FromHexString("00000000000000000000000000000000"),
        Convert.FromHexString("080e315dccc14e78902754d816da4138"),
        Convert.FromHexString("00000000000000000000000000000000"),
    ];

    private static readonly byte[][] OutputMasks =
    [
        Convert.FromHexString("d722a1baaa108af5c0d80b3cffed93e1"),
        Convert.FromHexString("4b668f57a903869dffdc7812b5703ec5"),
        Convert.FromHexString("bcb74bb1ceddd35e09c82a73e66376ee"),
        Convert.FromHexString("03e94bd912af458dc77af251726c16a5"),
    ];

    private static readonly byte[][] ChainMasks =
    [
        Convert.FromHexString("30e1e44faa036e66ded238dec605203a"),
        Convert.FromHexString("756eb00fe6fa0ea3b6f08b77fc724627"),
        Convert.FromHexString("1b5a6354a4f25931778ed005bc0f72e4"),
        Convert.FromHexString("6a6360e5e0c5eda4760f48d55e809284"),
    ];

    private static readonly string[] RoundKeysHex =
    [
        "523263286e2de137049c00832cd656070628a0846816a5207280964167be739daaa7fe01c2b15b21b031cd60d78fbefddd09aa0f1fb8f12eaf893c4e780682b3ba1ac7b3a5a2369d0a2b0ad3722d886072de17f3d77c216edd572bbdaf7aa3dd88d4d68a5fa8f7e482ffdc592d857f845f06895200ae7eb68251a2efafd4dd6b97c7f62b9769889d15382a72baecf71942af22dfd5c6aa42c0fe80307a1277296a7826bfc28ca7b268baa64b2d9d49bf",
        "d5a9ce40a0f13f2229f9fc95e08eec568e837ccb618bcbd7015ec427a8d2509339d0a009585b6bde5905aff9f1d7ff6a33c6a2a86b9dc9763298668fc34f99e5bf287b86d4b5b2f0e62dd47f25624d9a05cbc3b9d17e71493753a5361231e8ace2505270332e2339047d860f164c6ea38bcf5837b8e17b0ebc9cfd01aad093a27b13629bc3f219957f6ee494d5be7736cee667980d147e0d727a9a99a7c4edafafd5919340a4e654640182428969293a",
        "86989d3be7920dc2f5e37fd5f61124af7494da7735e813a22e6ac2d994cda344cb9ec155fe76d2f7d01c102e44d1b36af1f3c34e0f8511b9df9901979b48b2fdabc4975aa44186e37bd88774e0903589db5230bb7f13b65804cb312ce45b04a5c2a036d2bdb3808ab978b1a65d23b503a4754d9e19c6cd14a0be7cb2fd9dc9b17aa885ca636e48dec3d0346c3e4dfddd82fc4478e1920ca6224238ca1c0fc5177eedff55ed156b1c0842aafbfbe63371",
        "48cb53065e61a30ea823779991ed11e35c6b5d40f0605667e9369b7a54370eb8c4c0316034a06707dd96fc7d89a1f2c5f24997c7c6e9f0c01b7f0cbd92defe78e7f22b88211bdb483a64d7f5a8ba298d0357764a224cad0218287af7b092537a6cbaacad4ef601af56de7b58e64c2822058e3f234b783e8c1da645d4fbea6df602b27d2c49ca43a0546c0674af866b825dcd6e5514072df5406b2b81efed40033d2d5e53386c7df2add2e1aff7294558",
    ];

    private static readonly byte[] MacPrefix = "asdiuAD8AKA9a>/?"u8.ToArray();
    private static readonly byte[] MacSuffix = "!D4H&2*203kjgha9"u8.ToArray();
    private static readonly byte[] WrappingPrefix = "#l*GY&cqnwo*&5sd"u8.ToArray();
    private static readonly byte[] WrappingSuffix = "57bv&%niulqpdg3z"u8.ToArray();

    private readonly byte[] _receiverSap = new byte[128];
    private readonly byte[] _senderSap = new byte[128];
    private byte _mode;
    private bool _hasSetup, _hasHandshake;

    public FairPlayV2()
    {
        _receiverSap[1] = 1;
        RandomNumberGenerator.Fill(_receiverSap.AsSpan(2));
    }

    public byte[]? Setup(byte[] request)
    {
        _hasSetup = _hasHandshake = false;
        if (!ValidRecord(request, 1, 4) || request[12] != 2 || request[13] != 0 || request[14] >= 4 || request[15] != 0xbb) return null;
        var response = new byte[142];
        RecordHeader(response, 2, 130);
        response[12] = 2;
        response[13] = request[14];
        EncryptSap(request[14], _receiverSap, response.AsSpan(14, 128));
        _mode = request[14];
        _hasSetup = true;
        return response;
    }

    public byte[]? Handshake(byte[] request)
    {
        _hasHandshake = false;
        if (!_hasSetup || !ValidRecord(request, 3, 152) || request[12] != _mode
            || request[13] != 0x8f || request[14] != 0x1a || request[15] != 0x9c) return null;
        DecryptSap(_mode, request.AsSpan(16, 128), _senderSap);
        var expected = Confirmation();
        if (!CryptographicOperations.FixedTimeEquals(expected, request.AsSpan(144, 20))) return null;
        var response = new byte[32];
        RecordHeader(response, 4, 20);
        expected.CopyTo(response, 12);
        _hasHandshake = true;
        return response;
    }

    public byte[]? DecryptKey(byte[] ekey)
    {
        if (!_hasHandshake || ekey.Length != 72) return null;
        if (!ekey.AsSpan(0, 8).SequenceEqual("FPLY\x01\x02\x01\x00"u8) || BE32(ekey, 8) != 60 || BE32(ekey, 12) != 0 || BE32(ekey, 32) != 16)
            return null;

        var wrapping = MD5.HashData(Concat(WrappingPrefix, _senderSap, _receiverSap, WrappingSuffix));
        using var aes = Aes.Create();
        aes.Key = wrapping;
        var recovered = aes.DecryptEcb(ekey.AsSpan(56, 16), PaddingMode.None);
        for (int i = 0; i < 16; i++) recovered[i] ^= ekey[16 + i];

        var macKey = SHA1.HashData(Concat(MacPrefix, _senderSap, _receiverSap, MacSuffix));
        var authenticated = Concat(ekey.AsSpan(0, 36).ToArray(), recovered);
        var expected = HMACSHA1.HashData(macKey, authenticated);
        return CryptographicOperations.FixedTimeEquals(expected, ekey.AsSpan(36, 20)) ? recovered : null;
    }

    private byte[] Confirmation()
    {
        var macKey = SHA1.HashData(Concat(MacPrefix, _senderSap, _receiverSap, MacSuffix));
        return HMACSHA1.HashData(macKey, new byte[] { 2, 2 });
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var all = new byte[parts.Sum(p => p.Length)];
        int pos = 0;
        foreach (var p in parts) { p.CopyTo(all, pos); pos += p.Length; }
        return all;
    }

    private static uint BE32(byte[] b, int o) => (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]);

    private static bool ValidRecord(byte[] r, byte type, uint payloadLength) =>
        r.Length >= 12 && r[0] == 'F' && r[1] == 'P' && r[2] == 'L' && r[3] == 'Y' && r[4] == 2 && r[5] == 1 && r[6] == type && r[7] == 0
        && BE32(r, 8) == payloadLength && r.Length == 12 + payloadLength;

    private static void RecordHeader(byte[] r, byte type, uint payloadLength)
    {
        r[0] = (byte)'F'; r[1] = (byte)'P'; r[2] = (byte)'L'; r[3] = (byte)'Y';
        r[4] = 2; r[5] = 1; r[6] = type; r[7] = 0;
        r[8] = (byte)(payloadLength >> 24); r[9] = (byte)(payloadLength >> 16); r[10] = (byte)(payloadLength >> 8); r[11] = (byte)payloadLength;
    }

    private static byte[][] RoundKeys(byte mode)
    {
        var all = Convert.FromHexString(RoundKeysHex[mode]);
        var keys = new byte[11][];
        for (int i = 0; i < 11; i++) keys[i] = all.AsSpan(i * 16, 16).ToArray();
        return keys;
    }

    private static byte Mul(byte a, byte b)
    {
        byte p = 0;
        while (b != 0)
        {
            if ((b & 1) != 0) p ^= a;
            a = (byte)((a << 1) ^ ((a & 0x80) != 0 ? 0x1b : 0));
            b >>= 1;
        }
        return p;
    }

    private static void ShiftRows(Span<byte> s, bool inverse)
    {
        Span<byte> prev = stackalloc byte[16];
        s.CopyTo(prev);
        for (int row = 0; row < 4; row++)
            for (int col = 0; col < 4; col++)
                s[4 * col + row] = prev[4 * (inverse ? (col - row + 4) & 3 : (col + row) & 3) + row];
    }

    private static void MixColumns(Span<byte> s, bool inverse)
    {
        for (int c = 0; c < 4; c++)
        {
            int o = c * 4;
            byte a = s[o], b = s[o + 1], cc = s[o + 2], d = s[o + 3];
            if (!inverse)
            {
                s[o] = (byte)(Mul(a, 2) ^ Mul(b, 3) ^ cc ^ d);
                s[o + 1] = (byte)(a ^ Mul(b, 2) ^ Mul(cc, 3) ^ d);
                s[o + 2] = (byte)(a ^ b ^ Mul(cc, 2) ^ Mul(d, 3));
                s[o + 3] = (byte)(Mul(a, 3) ^ b ^ cc ^ Mul(d, 2));
            }
            else
            {
                s[o] = (byte)(Mul(a, 14) ^ Mul(b, 11) ^ Mul(cc, 13) ^ Mul(d, 9));
                s[o + 1] = (byte)(Mul(a, 9) ^ Mul(b, 14) ^ Mul(cc, 11) ^ Mul(d, 13));
                s[o + 2] = (byte)(Mul(a, 13) ^ Mul(b, 9) ^ Mul(cc, 14) ^ Mul(d, 11));
                s[o + 3] = (byte)(Mul(a, 11) ^ Mul(b, 13) ^ Mul(cc, 9) ^ Mul(d, 14));
            }
        }
    }

    private static void Xor(Span<byte> s, byte[] k)
    {
        for (int i = 0; i < 16; i++) s[i] ^= k[i];
    }

    private static void EncryptBlock(Span<byte> s, byte[][] keys)
    {
        Xor(s, keys[0]);
        for (int i = 0; i < 16; i++) s[i] = SBox[s[i]];
        ShiftRows(s, false);
        for (int round = 1; round < 10; round++)
        {
            MixColumns(s, false);
            Xor(s, keys[round]);
            for (int i = 0; i < 16; i++) s[i] = SBox[s[i]];
            ShiftRows(s, false);
        }
        Xor(s, keys[10]);
    }

    private static void DecryptBlock(Span<byte> s, byte[][] keys, byte[] inv)
    {
        Xor(s, keys[10]);
        for (int round = 9; round > 0; round--)
        {
            ShiftRows(s, true);
            for (int i = 0; i < 16; i++) s[i] = inv[s[i]];
            Xor(s, keys[round]);
            MixColumns(s, true);
        }
        ShiftRows(s, true);
        for (int i = 0; i < 16; i++) s[i] = inv[s[i]];
        Xor(s, keys[0]);
    }

    internal static void EncryptSap(byte mode, ReadOnlySpan<byte> plain, Span<byte> encrypted)
    {
        var keys = RoundKeys(mode);
        Span<byte> previous = stackalloc byte[16];
        Span<byte> state = stackalloc byte[16];
        for (int block = 0; block < 8; block++)
        {
            for (int i = 0; i < 16; i++)
            {
                state[i] = (byte)(plain[block * 16 + i] ^ InputMasks[mode][i]);
                if (block > 0) state[i] ^= (byte)(previous[i] ^ ChainMasks[mode][i]);
            }
            EncryptBlock(state, keys);
            state.CopyTo(previous);
            for (int i = 0; i < 16; i++) encrypted[block * 16 + i] = (byte)(state[i] ^ OutputMasks[mode][i]);
        }
    }

    internal static void DecryptSap(byte mode, ReadOnlySpan<byte> encrypted, Span<byte> plain)
    {
        var keys = RoundKeys(mode);
        var inv = new byte[256];
        for (int i = 0; i < 256; i++) inv[SBox[i]] = (byte)i;
        Span<byte> previous = stackalloc byte[16];
        Span<byte> state = stackalloc byte[16];
        Span<byte> current = stackalloc byte[16];
        for (int block = 0; block < 8; block++)
        {
            for (int i = 0; i < 16; i++) state[i] = (byte)(encrypted[block * 16 + i] ^ OutputMasks[mode][i]);
            state.CopyTo(current);
            DecryptBlock(state, keys, inv);
            for (int i = 0; i < 16; i++)
            {
                plain[block * 16 + i] = (byte)(state[i] ^ InputMasks[mode][i]);
                if (block > 0) plain[block * 16 + i] ^= (byte)(previous[i] ^ ChainMasks[mode][i]);
            }
            current.CopyTo(previous);
        }
    }
}
