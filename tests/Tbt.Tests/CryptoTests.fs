module Tbt.Tests.CryptoTests

open System
open System.Buffers.Binary
open Xunit
open Tbt.Contracts
open Tbt.Crypto
open Tbt.Crypto.Bootstrap
open Tbt.Wire
open Tbt.Tests.Vectors

[<Fact>]
let ``ChaCha20 block matches RFC 8439 section 2.3.2`` () =
    let key = Array.init 32 byte
    let nonce = hex "000000090000004a00000000"
    let out = Array.zeroCreate<byte> 64
    ChaCha20.block (ChaCha20.keyWords (ReadOnlySpan key)) 1u (ReadOnlySpan nonce) (Span out)
    Assert.Equal("10f1e7e4d13b5915500fdd1fa32071c4c7d1f4c733c068030422aa9ac3d46c4e"
                 + "d2826446079faa0914c2d705d98b02a2b5129cd1de164eb9cbd083e8a2503c4e", toHex (ReadOnlySpan out))

[<Fact>]
let ``short ChaCha blocks and stream tails match independent reference`` () =
    let key = Array.init 32 byte
    let words = ChaCha20.keyWords (ReadOnlySpan key)
    let nonce = hex "000000090000004a00000000"
    let cases =
        [| 4, "eead9dfbbc60443e9d6811bab8e60a3ac6001e0dfb985f65efcb0ea42454411c64747ef73d4766e0c20e19208e5cb11777d487263152e65dc5ff947fcab23b2b"
           10, "10f1e7e4d13b5915500fdd1fa32071c4c7d1f4c733c068030422aa9ac3d46c4ed2826446079faa0914c2d705d98b02a2b5129cd1de164eb9cbd083e8a2503c4e" |]
    for rounds, expectedHex in cases do
        let expected = hex expectedHex
        for len in [| 0; 8; 32; 63; 64 |] do
            let output = Array.create (len + 2) 0xA5uy
            ChaCha20.blockRounds rounds words 1u (ReadOnlySpan nonce) (Span(output, 1, len))
            Assert.Equal<byte[]>(expected.[0 .. len - 1], output.[1 .. len])
            Assert.Equal(0xA5uy, output.[0])
            Assert.Equal(0xA5uy, output.[len + 1])
        // The 65-byte case checks the first byte after a full-block boundary as well.
        for len in [| 0; 8; 32; 63; 64; 65 |] do
            let input = Array.init len (fun i -> byte (i % 256))
            let output = Array.zeroCreate<byte> len
            let scratch = Array.zeroCreate<uint32> 64
            ChaCha20.xorStreamRounds rounds words 1u (ReadOnlySpan nonce) (ReadOnlySpan input) (Span output) (Span scratch)
            for i in 0 .. min 63 (len - 1) do
                Assert.Equal(input.[i] ^^^ expected.[i], output.[i])
            if len = 65 then
                let next = Array.zeroCreate<byte> 1
                ChaCha20.blockRounds rounds words 2u (ReadOnlySpan nonce) (Span next)
                Assert.Equal(input.[64] ^^^ next.[0], output.[64])
            let inplace = Array.copy input
            ChaCha20.xorStreamRounds rounds words 1u (ReadOnlySpan nonce) (ReadOnlySpan inplace) (Span inplace) (Span scratch)
            Assert.Equal<byte[]>(output, inplace)

[<Fact>]
let ``ChaCha20 header mask matches RFC 9001 appendix A.5`` () =
    let m = ChaChaHeaderMask(ReadOnlySpan(hex "25a282b9e82f06f21f488917a4fc8f1b73573685608597d0efcb076b0ab7a7a4")) :> IHeaderMask
    let out = Array.zeroCreate<byte> 8
    m.Compute(ReadOnlySpan(hex "5e5cd55c41f69080575d7999c25a5bfb"), Span out)
    Assert.Equal("aefefe7d03", toHex (ReadOnlySpan out.[.. 4]))

[<Fact>]
let ``replay window accepts once, keeps 2^20 history and only moves on commit`` () =
    let w = ReplayWindow()
    Assert.True(w.Check 10UL)
    w.Commit 10UL
    Assert.False(w.Check 10UL)
    Assert.True(w.Check 9UL)
    Assert.True(w.Check 5_000_000UL)   // check alone moves nothing
    Assert.True(w.Check 9UL)
    w.Commit(10UL + uint64 ReplayWindow.Size - 1UL)
    Assert.False(w.Check 9UL)          // left of the window: too old
    Assert.False(w.Check 10UL)
    Assert.True(w.Check 11UL)

let private hs = lazy handshake.Value
let private hx (k: string) = hex (str hs.Value k)

let private serverHello () =
    { Status = ServerStatus.Ok; Suite = Suite.ChaCha20Poly1305; Caps = 0x0705us
      SessionId = Guid(ReadOnlySpan(hx "session_id_hex"), true); Symbol = 1344us; PathId = 0us
      MaxPaths = 256us; RxWinGrant0 = 4096us; EchoTimeMs = 1_800_000_000_000UL; Cookie = UInt128.Zero }

let private clientHello () =
    { Version = 2uy; Suites = Suite.ChaCha20Poly1305Bit; Caps = 0x0705us
      ClientId = Guid(ReadOnlySpan(hx "client_id_hex"), true); UnixTimeMs = 1_800_000_000_000UL
      MssClient = 1448us; MaxPaths = 256us }

[<Fact>]
let ``CLIENT_INIT and SERVER_INIT match the independent reference`` () =
    let psk = ReadOnlySpan(hx "psk_hex")
    let cn = hx "client_nonce_hex"
    let ci = ClientInit.build psk (ReadOnlySpan cn) (clientHello ()) ReadOnlySpan<byte>.Empty (ReadOnlySpan(Array.init 944 (fun i -> byte (7 * i))))
    Assert.Equal(str hs.Value "client_init_hex", toHex (ReadOnlySpan ci))
    let si = ServerInit.build psk (ReadOnlySpan cn) (ReadOnlySpan(hx "server_nonce_hex")) (serverHello ()) ReadOnlySpan<byte>.Empty (ReadOnlySpan(Array.init 948 (fun i -> byte (11 * i))))
    Assert.Equal(str hs.Value "server_init_hex", toHex (ReadOnlySpan si))
    match ClientInit.tryOpen psk (ReadOnlySpan ci) with
    | ValueSome(hello, _) -> Assert.Equal(clientHello (), hello)
    | ValueNone -> failwith "CLIENT_INIT did not open"
    match ServerInit.tryOpen psk (ReadOnlySpan cn) (ReadOnlySpan si) with
    | ValueSome(hello, pub) ->
        Assert.Equal(serverHello (), hello)
        Assert.True(X25519.isZero (ReadOnlySpan pub))
    | ValueNone -> failwith "SERVER_INIT did not open"
    // A wrong PSK or one flipped bit fails closed.
    Assert.True((ClientInit.tryOpen (ReadOnlySpan(Array.zeroCreate 32)) (ReadOnlySpan ci)).IsNone)
    ci.[700] <- ci.[700] ^^^ 1uy
    Assert.True((ClientInit.tryOpen psk (ReadOnlySpan ci)).IsNone)

[<Fact>]
let ``a cookie retry keeps the frozen ciphertext`` () =
    let psk = ReadOnlySpan(hx "psk_hex")
    let ci = hx "client_init_hex"
    let retry = ClientInit.withCookie (ReadOnlySpan ci) (ReadOnlySpan(Array.create 16 0xEEuy))
    Assert.True((ReadOnlySpan retry).Slice(56).SequenceEqual((ReadOnlySpan ci).Slice 56))
    Assert.True((ClientInit.tryOpen psk (ReadOnlySpan retry)).IsSome)
    Assert.Equal("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", toHex (ClientInit.cookie (ReadOnlySpan retry)))

let private keys () =
    SessionKeys(hx "psk_hex", hx "client_nonce_hex", hx "server_nonce_hex", Guid(ReadOnlySpan(hx "session_id_hex"), true),
                Guid(ReadOnlySpan(hx "client_id_hex"), true), Suite.ChaCha20Poly1305, 1415, hx "client_init_hex", hx "server_init_hex")

[<Fact>]
let ``session key schedule matches the independent reference`` () =
    let k = keys ()
    Assert.Equal(str hs.Value "th_hex", toHex (ReadOnlySpan k.TranscriptHash))
    Assert.Equal(str hs.Value "k_up0_hex", toHex (ReadOnlySpan(k.UpKey 0u)))
    Assert.Equal(str hs.Value "k_down0_hex", toHex (ReadOnlySpan(k.DownKey 0u)))
    Assert.Equal(str hs.Value "hp_up_hex", toHex (ReadOnlySpan k.HpUp))
    Assert.Equal(str hs.Value "hp_down_hex", toHex (ReadOnlySpan k.HpDown))
    Assert.Equal(str hs.Value "graph_seed_up", $"0x{k.GraphSeedUp:x16}")
    Assert.Equal(str hs.Value "graph_seed_down", $"0x{k.GraphSeedDown:x16}")
    Assert.Equal(str hs.Value "k_path_hex", toHex (ReadOnlySpan k.PathKey))
    Assert.Equal(str hs.Value "k_up1_hex", toHex (ReadOnlySpan(k.UpKey 1u)))

let private makeFrame () =
    let f = Array.zeroCreate<byte> 1415
    FrameMath.writeChunkHeader 1344 (Span f)
    (hex (str hs.Value "frame_meta_hex")).CopyTo(f, Layout.MetaOffset)
    for i in 0 .. 1343 do f.[Layout.SymbolOffset + i] <- byte ((i * 13 + 5) % 256)
    f.[1413] <- 13uy
    f.[1414] <- 10uy
    f

[<Fact>]
let ``a sealed data frame matches the independent reference and opens once`` () =
    let k = keys ()
    let table = KeyTable()
    table.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let sealer = CellSealer(Direction.Up, 1344, table, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let f = makeFrame ()
    let counter = Convert.ToUInt64(str hs.Value "frame_counter", 16)
    sealer.Seal(Span f, counter, 7us)
    Assert.Equal(str hs.Value "frame_hex", toHex (ReadOnlySpan f))
    let rtable = KeyTable()
    rtable.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let opener = CellOpener(Direction.Up, 1344, rtable, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let copy = Array.copy f
    let mutable c = 0UL
    Assert.True(opener.TryOpen(Span f, 7us, &c))
    Assert.Equal(counter, c)
    Assert.True((ReadOnlySpan f).Slice(Layout.MetaOffset, 40).SequenceEqual(ReadOnlySpan(hex (str hs.Value "frame_meta_hex"))))
    // The same bytes again are a replay; a frame moved to another path fails the tag.
    Assert.False(opener.TryOpen(Span(Array.copy copy), 7us, &c))
    Assert.Equal(1L, opener.ReplayDrops)

[<Fact>]
let ``a frame on a wrong path or with a flipped bit fails and leaves the window unchanged`` () =
    let k = keys ()
    let t1 = KeyTable()
    t1.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let t2 = KeyTable()
    t2.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let sealer = CellSealer(Direction.Up, 1344, t1, NoHeaderMask())
    let opener = CellOpener(Direction.Up, 1344, t2, NoHeaderMask())
    let f = makeFrame ()
    sealer.Seal(Span f, 42UL, 3us)
    Assert.Equal(42UL, BinaryPrimitives.ReadUInt64BigEndian(ReadOnlySpan(f, 5, 8)))   // HP off: clear
    let mutable c = 0UL
    Assert.False(opener.TryOpen(Span(Array.copy f), 4us, &c))
    let bad = Array.copy f
    bad.[600] <- bad.[600] ^^^ 1uy
    Assert.False(opener.TryOpen(Span bad, 3us, &c))
    Assert.Equal(2L, opener.AuthFails)
    Assert.True(opener.TryOpen(Span f, 3us, &c))

[<Fact>]
let ``key table selects one generation per counter interval`` () =
    let k = keys ()
    let send = KeyTable()
    send.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let recv = KeyTable()
    recv.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    recv.Install(1u, ReadOnlySpan(k.UpKey 1u), 5000UL)
    send.Install(1u, ReadOnlySpan(k.UpKey 1u), 5000UL)
    let sealer = CellSealer(Direction.Up, 1344, send, NoHeaderMask())
    let opener = CellOpener(Direction.Up, 1344, recv, NoHeaderMask())
    let mutable c = 0UL
    for counter in [ 4999UL; 5000UL ] do
        let f = makeFrame ()
        sealer.Seal(Span f, counter, 1us)
        Assert.True(opener.TryOpen(Span f, 1us, &c))
    recv.RetireOldest()
    let late = makeFrame ()
    sealer.Seal(Span late, 4998UL, 1us)
    Assert.False(opener.TryOpen(Span late, 1us, &c))   // old interval removed: no trial decryption
    Assert.Throws<ArgumentException>(fun () -> recv.Install(5u, ReadOnlySpan(k.UpKey 1u), 9000UL)) |> ignore

[<Fact>]
let ``JOIN and JOIN_ACK match the JOINACK2 vectors byte for byte`` () =
    let v = joinAck.Value
    let kPath = ReadOnlySpan(hex (str v "key_path_hex"))
    let nonce = ReadOnlySpan(hex (str v "join_nonce_hex"))
    let req: Join.JoinRequest = { PathId = 256us; Incarnation = 7u; MssClient = 1460us; Role = Join.JoinRole.Lane }
    let wire = Join.buildRequest kPath nonce req (ReadOnlySpan(Array.init 1031 byte))
    Assert.Equal(str v "join_wire_hex", toHex (ReadOnlySpan wire))
    Assert.Equal(ValueSome req, Join.tryOpenRequest kPath (ReadOnlySpan wire))
    let jth = Join.transcriptHash (ReadOnlySpan wire)
    Assert.Equal(str v "jth_hex", toHex (ReadOnlySpan jth))
    let ack: Join.JoinAck =
        { Status = Join.JoinStatus.Accept; Role = Join.JoinRole.Lane; Suite = 2uy
          SessionId = Guid(ReadOnlySpan(hex (str v "session_id_hex")), true); PathId = 256us; Incarnation = 7u
          Symbol = 1344us; MaxPaths = 288us; Caps = 0x070dus; MssClient = 1460us; MssServer = 1440us }
    let ackWire = Join.buildAck kPath nonce (ReadOnlySpan jth) ack (ReadOnlySpan(Array.init 968 (fun i -> byte (0x55 + i))))
    Assert.Equal(str v "ack_wire_hex", toHex (ReadOnlySpan ackWire))
    Assert.Equal(ValueSome ack, Join.tryOpenAck kPath nonce (ReadOnlySpan jth) (ReadOnlySpan ackWire))
    // An ACK for another request transcript is rejected.
    let otherJth = Array.copy jth
    otherJth.[0] <- otherJth.[0] ^^^ 1uy
    Assert.True((Join.tryOpenAck kPath nonce (ReadOnlySpan otherJth) (ReadOnlySpan ackWire)).IsNone)
    Assert.True((Join.tryOpenRequest (ReadOnlySpan(Array.zeroCreate 32)) (ReadOnlySpan wire)).IsNone)

[<Fact>]
let ``seal, open and parity render allocate nothing in steady state`` () =
    let k = keys ()
    let t1 = KeyTable()
    t1.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let t2 = KeyTable()
    t2.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let sealer = CellSealer(Direction.Up, 1344, t1, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let opener = CellOpener(Direction.Up, 1344, t2, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let enc = Tbt.Codec.Encoder(k.GraphSeedUp, 1344, 512)
    let mutable sym = Span<byte>.Empty
    for t in 0 .. 299 do
        for slot in 0 .. 15 do
            if enc.TryGetFillSlot(slot, &sym) then sym.Fill(byte (t + slot))
        enc.Seal 16 |> ignore
    let f = makeFrame ()
    let mutable c = 0UL
    let mutable before = 0L
    for first in [| 0UL; 1000UL |] do   // round 1 warms up JIT and pools; round 2 is measured
        before <- GC.GetAllocatedBytesForCurrentThread()
        for i in 0UL .. 199UL do
            enc.TryRenderParity(299UL, int (i % 48UL), CodeField.Gf16, false, Span(f, Layout.SymbolOffset, 1344)) |> ignore
            sealer.Seal(Span f, first + i, 1us)
            opener.TryOpen(Span f, 1us, &c) |> ignore
    Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before)
    Assert.Equal(1199UL, c)

[<Fact>]
let ``Poly1305 matches RFC 8439 section 2.5.2`` () =
    let mac = Poly1305()
    mac.Init(ReadOnlySpan(hex "85d6be7857556d337f4452fe42d506a80103808afb0db2fd4abff6af4149f51b"))
    mac.Update(ReadOnlySpan(Text.Encoding.ASCII.GetBytes "Cryptographic Forum Research Group"), false)
    let tag = Array.zeroCreate<byte> 16
    mac.Finish(Span tag)
    Assert.Equal("a8061dc1305136c6c22b8baf0c0127a9", toHex (ReadOnlySpan tag))

let private rfcAeadPlain =
    "Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it."

[<Fact>]
let ``AEAD matches RFC 8439 section 2.8.2`` () =
    let key = hex "808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f"
    let nonce = hex "070000004041424344454647"
    let aad = hex "50515253c0c1c2c3c4c5c6c7"
    let plain = Text.Encoding.ASCII.GetBytes rfcAeadPlain
    let cipher = Array.zeroCreate<byte> plain.Length
    let tag = Array.zeroCreate<byte> 16
    // Managed core (not the platform AEAD) must match the RFC vector itself.
    let aead = ChaCha20Poly1305Aead(ReadOnlySpan key, platform = false)
    aead.Encrypt(ReadOnlySpan nonce, ReadOnlySpan plain, Span cipher, Span tag, ReadOnlySpan aad)
    Assert.StartsWith("d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d6", toHex (ReadOnlySpan cipher))
    Assert.EndsWith("6116", toHex (ReadOnlySpan cipher))
    Assert.Equal("1ae10b594f09e26a7e902ecbd0600691", toHex (ReadOnlySpan tag))
    let back = Array.zeroCreate<byte> plain.Length
    Assert.True(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span back, ReadOnlySpan aad))
    Assert.Equal<byte[]>(plain, back)
    tag.[15] <- tag.[15] ^^^ 0x80uy
    Array.Clear back
    Assert.False(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span back, ReadOnlySpan aad))
    Assert.All(back, fun b -> Assert.Equal(0uy, b))

[<Fact>]
let ``platform decrypt matches managed, including in place, and a bad tag writes nothing`` () =
    if Security.Cryptography.ChaCha20Poly1305.IsSupported then
        let rng = Random 23
        for len in [| 0; 1; 63; 64; 65; 255; 1344; 2048; 3000 |] do
            let key, nonce, aad = Array.zeroCreate 32, Array.zeroCreate 12, Array.zeroCreate 18
            let plain = Array.init len byte
            rng.NextBytes key
            rng.NextBytes nonce
            rng.NextBytes aad
            let cipher, tag = Array.zeroCreate len, Array.zeroCreate 16
            ChaCha20Poly1305Aead(ReadOnlySpan key, platform = false).Encrypt(ReadOnlySpan nonce, ReadOnlySpan plain, Span cipher, Span tag, ReadOnlySpan aad)
            let separated = Array.create len 0xA5uy
            let aead = ChaCha20Poly1305Aead(ReadOnlySpan key)
            Assert.True(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span separated, ReadOnlySpan aad))
            Assert.Equal<byte[]>(plain, separated)
            let inplace = Array.copy cipher
            Assert.True(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan inplace, ReadOnlySpan tag, Span inplace, ReadOnlySpan aad))
            Assert.Equal<byte[]>(plain, inplace)
            let marker = Array.create len 0x5Auy
            tag.[0] <- tag.[0] ^^^ 1uy
            Assert.False(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span marker, ReadOnlySpan aad))
            Assert.True(marker |> Array.forall (fun b -> b = 0x5Auy))
            let unchanged = Array.copy cipher
            Assert.False(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span cipher, ReadOnlySpan aad))
            Assert.Equal<byte[]>(unchanged, cipher)
            tag.[0] <- tag.[0] ^^^ 1uy
            aad.[0] <- aad.[0] ^^^ 1uy
            Assert.False(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span marker, ReadOnlySpan aad))
            Assert.True(marker |> Array.forall (fun b -> b = 0x5Auy))
            aad.[0] <- aad.[0] ^^^ 1uy
            if len > 0 then
                cipher.[0] <- cipher.[0] ^^^ 1uy
                let tampered = Array.copy cipher
                Assert.False(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span cipher, ReadOnlySpan aad))
                Assert.Equal<byte[]>(tampered, cipher)

[<Fact>]
let ``ChaCha AEAD decrypts overlapping buffers only after authentication`` () =
    let key = Array.init 32 (fun i -> byte (i * 7 + 3))
    let nonce = Array.init 12 (fun i -> byte (i * 11 + 1))
    let aad = Array.init 18 (fun i -> byte (i * 5 + 2))
    for rounds in [| 4; 10 |] do
        for platform in [| false; true |] do
            let aead = ChaCha20Poly1305Aead(ReadOnlySpan key, rounds, platform)
            for len in [| 0; 1; 15; 16; 31; 32; 63; 64; 65; 255; 256; 511; 512; 513 |] do
                let original = Array.init len (fun i -> byte (i * 13 + 17))
                let cipher = Array.zeroCreate<byte> len
                let tag = Array.zeroCreate<byte> 16
                ChaCha20Poly1305Aead(ReadOnlySpan key, rounds, false).Encrypt(ReadOnlySpan nonce, ReadOnlySpan original, Span cipher, Span tag, ReadOnlySpan aad)
                let separate = Array.create len 0xA5uy
                Assert.True(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span separate, ReadOnlySpan aad))
                Assert.Equal<byte[]>(original, separate)
                let forged = Array.copy tag
                forged.[0] <- forged.[0] ^^^ 1uy
                Array.Fill(separate, 0x5Auy)
                Assert.False(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan forged, Span separate, ReadOnlySpan aad))
                Assert.Equal<byte[]>(Array.create len 0x5Auy, separate)
                for struct (srcOffset, dstOffset) in [| struct (1, 1); struct (0, 1); struct (1, 0) |] do
                    let buffer = Array.create (len + 1) 0xA5uy
                    Array.Copy(cipher, 0, buffer, srcOffset, len)
                    Assert.True(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan(buffer, srcOffset, len), ReadOnlySpan tag, Span(buffer, dstOffset, len), ReadOnlySpan aad))
                    Assert.Equal<byte[]>(original, buffer.[dstOffset .. dstOffset + len - 1])
                    for tamper in 0 .. 2 do
                        let input = Array.create (len + 1) 0xA5uy
                        Array.Copy(cipher, 0, input, srcOffset, len)
                        let badTag = Array.copy tag
                        let badAad = Array.copy aad
                        if tamper = 0 then badTag.[0] <- badTag.[0] ^^^ 1uy
                        elif tamper = 1 then badAad.[0] <- badAad.[0] ^^^ 1uy
                        elif len > 0 then input.[srcOffset] <- input.[srcOffset] ^^^ 1uy
                        else badTag.[0] <- badTag.[0] ^^^ 1uy
                        let before = Array.copy input
                        Assert.False(aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan(input, srcOffset, len), ReadOnlySpan badTag, Span(input, dstOffset, len), ReadOnlySpan badAad))
                        Assert.Equal<byte[]>(before, input)

[<Fact>]
let ``ChaCha decrypt retains nonce when output overlaps it`` () =
    let key = Array.init 32 (fun i -> byte (i * 7 + 3))
    let aad = Array.init 18 byte
    for rounds in [| 4; 10 |] do
        for platform in [| false; true |] do
            let aead = ChaCha20Poly1305Aead(ReadOnlySpan key, rounds, platform)
            for len in [| 1; 63; 64; 65; 255; 256; 257; 511; 512; 513; 2049; 3000 |] do
                for nonceOffset in [| 0; max 0 (len - 6) |] do
                    let output = Array.init (max len (nonceOffset + 12)) (fun i -> byte (i * 13 + 9))
                    let nonce = output.[nonceOffset .. nonceOffset + 11]
                    let original = Array.init len (fun i -> byte (i * 3 + 1))
                    let cipher = Array.zeroCreate<byte> len
                    let tag = Array.zeroCreate<byte> 16
                    aead.Encrypt(ReadOnlySpan nonce, ReadOnlySpan original, Span cipher, Span tag, ReadOnlySpan aad)
                    let before = Array.copy output
                    let badTag = Array.copy tag
                    badTag.[0] <- badTag.[0] ^^^ 1uy
                    Assert.False(aead.TryDecrypt(ReadOnlySpan(output, nonceOffset, 12), ReadOnlySpan cipher, ReadOnlySpan badTag, Span(output, 0, len), ReadOnlySpan aad))
                    Assert.Equal<byte[]>(before, output)
                    Assert.True(aead.TryDecrypt(ReadOnlySpan(output, nonceOffset, 12), ReadOnlySpan cipher, ReadOnlySpan tag, Span(output, 0, len), ReadOnlySpan aad))
                    Assert.Equal<byte[]>(original, output.[0 .. len - 1])

[<Fact>]
let ``ChaCha encryption rejects unsafe overlaps before writing`` () =
    let key = Array.init 32 byte
    for rounds in [| 4; 10 |] do
        for platform in [| false; true |] do
            let aead = ChaCha20Poly1305Aead(ReadOnlySpan key, rounds, platform)
            // Disjoint ranges in one array except for the overlap selected below.
            for case in 0 .. 6 do
                let buffer = Array.init 256 (fun i -> byte i)
                let before = Array.copy buffer
                let plainAt, cipherAt, tagAt, nonceAt, aadAt =
                    match case with
                    | 0 -> 0, 1, 128, 160, 192  // partial plain/cipher
                    | 1 -> 0, 64, 128, 64, 192  // nonce/cipher
                    | 2 -> 0, 64, 128, 160, 64  // AAD/cipher
                    | 3 -> 0, 64, 64, 160, 192   // tag/cipher
                    | 4 -> 0, 64, 0, 160, 192    // tag/plain
                    | 5 -> 0, 64, 128, 128, 192  // tag/nonce
                    | _ -> 0, 64, 128, 160, 128  // tag/AAD
                Assert.Throws<ArgumentException>(fun () ->
                    aead.Encrypt(ReadOnlySpan(buffer, nonceAt, 12), ReadOnlySpan(buffer, plainAt, 32), Span(buffer, cipherAt, 32), Span(buffer, tagAt, 16), ReadOnlySpan(buffer, aadAt, 18))) |> ignore
                Assert.Equal<byte[]>(before, buffer)

[<Fact>]
let ``AEAD agrees with the platform implementation on random inputs`` () =
    if Security.Cryptography.ChaCha20Poly1305.IsSupported then
        let rng = Random 7
        for round in 0 .. 299 do
            let key = Array.zeroCreate<byte> 32
            let nonce = Array.zeroCreate<byte> 12
            rng.NextBytes key
            rng.NextBytes nonce
            let plain = Array.zeroCreate<byte> (if round < 200 then round else rng.Next(0, 3000))
            let aad = Array.zeroCreate<byte> (rng.Next(0, 40))
            rng.NextBytes plain
            rng.NextBytes aad
            let c1 = Array.zeroCreate<byte> plain.Length
            let t1 = Array.zeroCreate<byte> 16
            ChaCha20Poly1305Aead(ReadOnlySpan key, platform = false).Encrypt(ReadOnlySpan nonce, ReadOnlySpan plain, Span c1, Span t1, ReadOnlySpan aad)
            let c2 = Array.zeroCreate<byte> plain.Length
            let t2 = Array.zeroCreate<byte> 16
            use bcl = new Security.Cryptography.ChaCha20Poly1305(key)
            bcl.Encrypt(nonce, plain, c2, t2, aad)
            Assert.Equal(toHex (ReadOnlySpan c2), toHex (ReadOnlySpan c1))
            Assert.Equal(toHex (ReadOnlySpan t2), toHex (ReadOnlySpan t1))

[<Fact>]
let ``managed AEAD agrees with the platform on edge and random lengths`` () =
    if Security.Cryptography.ChaCha20Poly1305.IsSupported then
        let edges = [| 0; 1; 15; 16; 17; 31; 32; 33; 63; 64; 65; 127; 128; 255; 256; 1024; 1384; 1385; 2048; 3000 |]
        let aadLens = [| 0; 1; 15; 16; 17; 18; 32; 40; 64 |]
        let rng = Random 11
        let trial (plainLen: int) (aadLen: int) (seed: int) =
            let rng = Random seed
            let key, nonce = Array.zeroCreate<byte> 32, Array.zeroCreate<byte> 12
            rng.NextBytes key
            rng.NextBytes nonce
            let plain = Array.zeroCreate<byte> plainLen
            let aad = Array.zeroCreate<byte> aadLen
            rng.NextBytes plain
            rng.NextBytes aad
            let c1, t1 = Array.zeroCreate<byte> plainLen, Array.zeroCreate 16
            let c2, t2 = Array.zeroCreate<byte> plainLen, Array.zeroCreate 16
            ChaCha20Poly1305Aead(ReadOnlySpan key, platform = false).Encrypt(ReadOnlySpan nonce, ReadOnlySpan plain, Span c1, Span t1, ReadOnlySpan aad)
            use bcl = new Security.Cryptography.ChaCha20Poly1305(key)
            bcl.Encrypt(nonce, plain, c2, t2, aad)
            Assert.Equal(toHex (ReadOnlySpan c2), toHex (ReadOnlySpan c1))
            Assert.Equal(toHex (ReadOnlySpan t2), toHex (ReadOnlySpan t1))
            let back = Array.zeroCreate<byte> plainLen
            Assert.True(ChaCha20Poly1305Aead(ReadOnlySpan key, platform = false).TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan c2, ReadOnlySpan t2, Span back, ReadOnlySpan aad))
            Assert.Equal<byte[]>(plain, back)
        for p in edges do
            for a in aadLens do
                trial p a (p * 131 + a * 17 + 3)
        for i in 0 .. 199 do
            trial (rng.Next(0, 4000)) (rng.Next(0, 80)) (1000 + i)

[<Fact>]
let ``a forged frame costs no exception and no allocation`` () =
    let k = keys ()
    let table = KeyTable()
    table.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let opener = CellOpener(Direction.Up, 1344, table, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let forged = makeFrame ()
    let mutable c = 0UL
    let mutable before = 0L
    for _ in 1 .. 2 do
        before <- GC.GetAllocatedBytesForCurrentThread()
        for i in 0 .. 999 do
            forged.[100] <- byte i
            opener.TryOpen(Span forged, 1us, &c) |> ignore
    Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before)
    Assert.Equal(2000L, opener.AuthFails)

[<Fact>]
let ``a pre-opened frame matches a normal open and keeps replay, wrong-path and stale-key behaviour`` () =
    let k = keys ()
    let send = KeyTable()
    send.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    send.Install(1u, ReadOnlySpan(k.UpKey 1u), 5000UL)
    let sealer = CellSealer(Direction.Up, 1344, send, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let recv = KeyTable()
    recv.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let normal = KeyTable()
    normal.Install(0u, ReadOnlySpan(k.UpKey 0u), 0UL)
    let opener = CellOpener(Direction.Up, 1344, recv, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let refOpener = CellOpener(Direction.Up, 1344, normal, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let copyTable = KeyTable()
    copyTable.Load([| struct (0u, 0UL, Array.copy (k.UpKey 0u)) |])
    let pre = CellPreOpener(Direction.Up, 1344, copyTable, ChaChaHeaderMask(ReadOnlySpan k.HpUp))
    let mutable c = 0UL
    let mutable c2 = 0UL
    for counter in [ 1UL; 77UL; 4999UL ] do
        let f = makeFrame ()
        sealer.Seal(Span f, counter, 9us)
        let g = Array.copy f
        Assert.True(pre.TryDecrypt(Span f, 9us, &c))
        Assert.Equal(counter, c)
        Assert.True(opener.AcceptOpened c)
        Assert.True(refOpener.TryOpen(Span g, 9us, &c2))
        Assert.True((ReadOnlySpan f).SequenceEqual(ReadOnlySpan g))   // byte-identical plaintext
        // A second copy: decrypts again, but the replay window drops it.
        let again = makeFrame ()
        sealer.Seal(Span again, counter, 9us)
        Assert.True(pre.TryDecrypt(Span again, 9us, &c))
        Assert.False(opener.AcceptOpened c)
    Assert.Equal(3L, opener.ReplayDrops)
    // Wrong path or flipped bit: false and the frame left as it was (the fallback can open it).
    let f = makeFrame ()
    sealer.Seal(Span f, 100UL, 9us)
    let before = Array.copy f
    Assert.False(pre.TryDecrypt(Span f, 8us, &c))
    Assert.True((ReadOnlySpan f).SequenceEqual(ReadOnlySpan before))
    // A frame under a key the copy does not have yet: false, unchanged; after Load it opens.
    let n = makeFrame ()
    sealer.Seal(Span n, 5001UL, 9us)
    let nb = Array.copy n
    Assert.False(pre.TryDecrypt(Span n, 9us, &c))
    Assert.True((ReadOnlySpan n).SequenceEqual(ReadOnlySpan nb))
    recv.Install(1u, ReadOnlySpan(k.UpKey 1u), 5000UL)
    copyTable.Load([| struct (0u, 0UL, Array.copy (k.UpKey 0u)); struct (1u, 5000UL, Array.copy (k.UpKey 1u)) |])
    Assert.True(pre.TryDecrypt(Span n, 9us, &c))
    Assert.True(opener.AcceptOpened c)
    // Session retired the old key: an old-interval frame opened by a stale copy is refused.
    let late = makeFrame ()
    sealer.Seal(Span late, 4000UL, 9us)
    Assert.True(pre.TryDecrypt(Span late, 9us, &c))
    recv.RetireOldest()
    Assert.False(opener.AcceptOpened c)
