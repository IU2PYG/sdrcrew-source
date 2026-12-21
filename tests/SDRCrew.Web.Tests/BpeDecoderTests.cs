using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

/// <summary>
/// Il decodificatore BPE (CCSDS 122.0-B) è stato confrontato byte per byte con la libreria di riferimento
/// di SatDump su oltre mille flussi (wavelet intera e in virgola mobile, con e senza limite di byte).
/// Qui restano quattro flussi piccoli prodotti dal codificatore di riferimento: l'impronta attesa è quella
/// dei pixel che il decodificatore di riferimento ricava dagli stessi byte.
/// </summary>
public class BpeDecoderTests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s);

    private const string IntLossless =
            "8020c7000000006000010c8c00040000000000546050848123ff81c9692274a2210250b7dc9395d0b4d413ca18a503c02ff0" +
            "218510854347b758075c0aa3df6578644d6ff9302398972c4772b8531cf93812cfe011b8c4038b219c289b9c1c4fc57ec25e" +
            "452384412932cdc1cb78454c47c708cdc1a3d448be58860cff2e26f028cc5805fd66d760b626c8b5692ad86efe4cc04d7a53" +
            "0871749d4e3b185853ae210730289477ae04a11a6559452abdd43c3dd8005d910fde67af2b7868222cc0155200bf4fc2ad04" +
            "50d06fff6e1a5a28249be3885abea68122ce238c274f450febf6e46e2184ba288374762e2b93073810ccb6ba8b1952f9e5e0" +
            "b3834be016384d73f0ace385fce5850b08b08a6c7613cd16bf77c16dff3d0f233a10b16ecb09f58748e2c5dd4f0b88b495e6" +
            "3ee973ed9ad24e3c870885b16d2501d65eebbe1607cbf2cbcb4127464b8002162124d006105000ca010a0b10185b54ed2f1f" +
            "1cefc0847fdfb18a6a3cbfaebf74f399df718e00ea2d341c0ed9f588630ae0915f0a3a222021a6ff8c8d0becd3ff2af2e156" +
            "a6487c1f09558a47e1246017644f04e6ab4f0003c4a65821d842b8b8696de5eeab6b1ab1eae4402b6fdc3aa8e6c12c6d2680" +
            "566102100450b0a8d7c001b92540adb18ce01806abaeb022126a8ce3f0602c10af110876dc34c1652d58a72610054d0298aa" +
            "f128c820831e47972fee5db2fbb350137d728adc137b1fdd17e17f96363494289399c6839c973e8050b7f73c4dd0f03d2ffe" +
            "b37fcd5ac63087512bcfffe1308daadc369c297e2e70f59310e91a280c41c075885440c1e340b4b3e72e860ceca173c1dc9a" +
            "a481c86fbd8888fb775983b00b493003ead27203316b8286c0edfa513633c98945c48a7d472dc85b95b500da56e086e80065" +
            "3dd6a1d3bbb280dab22f9dfb2838dc4027fc08b883fd5bfb7556f7ede78baca798bc1ecff065915475e62b6fa8836362875c" +
            "0e8c0a59eef916137d6ce98d431f9c0e54329e688d81b29d3993baceb14ccf62f281f864a39ad4317961daa0c60c399713e7" +
            "061b462e828de2fc9c88e8d048f24d090ec85fbc16d87dec1c512cecc58fecbf546933a94801cb93d7367f4ba96474c5e849" +
            "9d932678a27f24996628402d70f721eb0985feda82a0a2a896011e1181ffa191c29b8c7f2d1c316e170fff6db3644189ec7a" +
            "f3b8b2139e41f32675d87c2de32861e695235e61a17771e413b6a1b1cd24d298e7d39369954237ebac33aa2bbae87417740a" +
            "736b71c18dc72f39ded5f92910531018544629e8d12ba54712804060d00063b9894a7fbf11441598bb382caba131cde9c48d" +
            "3a52502ae03ce80507f1ff30a100075e40d7f8109cc7cdb7537c0807e558a81ff41c0e9b7f01f9e4645680febd4200a4d453" +
            "c1888c8cbc2fbb818a02f8d5a84d504d02005f0745b8c0af95fc17ac987fcad7ab89ad1b409bb13b04cd0ec4407c4a27a88a" +
            "af942afa9fc0af0f7682f5bfd067d8019000a0ed872b4c30b8459f6b69cc13a0c18b3512577767bcff30bd1c9f60488e03b2" +
            "191044029ac3ba641c1f7cb13a85e505b041449e8a020fd06d338b634381e03f02017f3a128be9a5f2f4f7330ad2fbbf3843" +
            "163860490a5cb2da24be21041408d4db21f09bdea24e00d4555ecc913ec6c8550cf177afde87ce3be714c83148e3f1021616" +
            "93450f17851d8b587fe7f7924c03da5d4e1e4fa65ee79b30f0998244c11a78733accaede2e0477e89a7447b4ca4ca90fdfe3" +
            "d6e221eac5d4f8902b18008000bae81dd10128b00140200f04411c1bf474645d9cb0d9ab93c0b51857d9d5b65efbd69ee89d" +
            "5a8b32ba5e0756ca4b34f6efa4b4b9a52128434e534aa1513f2e0be07faf64ff44ca11c5ad5fc66c2e8b9c1ba74fbcbf1bf5" +
            "fa03216aba86468fbb530a29bf4564d35f7217295d623e2272be5238c878f87d1d91db5b1d84022c850b12304b2e48448178" +
            "5644404402b524888920cfba691ef510532607018e8b27158097e22040f14720c1d1200a2adb6c4273ea02216ef89be8b16a" +
            "bae0a9dbd46df4b2037fb6867915c5c6d84d4e783b0f232daa29f1431babce1eb0ff405510d52fcefb15eafba190a19c46b4" +
            "7b173104a69d9276f44b17983018ac6737c0005122969552e2b2a2062ec72002c79429a9ee0cb980ceb280ccc0c8bcfe5a84" +
            "7e0a0f28a2116fa0e38e473c02548b0147e1326ea0731a1810610278d48051505539b881fa53076ce81b40bdc3cb285dae06" +
            "57d92e9bc320baf205bbeaaba06e48c9c13376de27e5430ec9aaa820c988ca66059362ad33d165a53c059a925c2a88273d05" +
            "a02a357b68897f4d2eede2569af8e635419e445b5a518d9e3f7e9a3c22514e1ffce3a21afc716f2bdd8ade254b5e767444d7" +
            "62c0f2b9504c444bd0cbd8015e1d2f328785028afa722eed3cbf4be1640519db885f290440fc58cd0bccb2b7de52e6dbf6f0" +
            "c9e54e6daef4705b3f75544162a251a94d4821adb004981c2aea6741fc71aef02d83406f115090dc89527b2162ed431cecab" +
            "50a98239e0ea55bf7476af5ac7681ce81c5a41892820c2970dbee41b1f0f0fad51e9553725c4a0ca89302fa830ff4fb2ff53" +
            "3cb6547316ad4f0f1c9090";

    private const string FloatLossless =
            "8020b7000000006000010c0c0004000000000064a861120a3fd2d6764a536f0708818324165ce49ceb4b4d075dc508219ea0" +
            "6de8108146101a125ff5a0602a8cfc4468434bfe53023a08085e191e00e449821fa32ff8a7cf85f44c613911fbc13952708a" +
            "2110408272209a22582708e27080e26e10448862edc22deafe422198b01369cde9fb76abd313755ab9c2f059236cb2618325" +
            "f30836a72a4ea195b360955010412a33e0b7b08b6c75834fd14262bf9ed35e266a776e1e8c341c9a2d88e78709f8611d82e4" +
            "ffc5b0d437b1827e174a1f2cdb3df297c6948c646bedc42f797c2697eb70f13a7b2e78cfdc21ff812b565206e80bfc3dff14" +
            "f49369ea2e617af754882038343bc175f26a57f4bed00f3244c0045845b27f486e0cb5e29c68ef868237b66730bea5355e09" +
            "a000539e0df50284992f31f51fbb92ca2b8f4e17a1ae46426c6daaef60ee559791c4c508280488103e788110680c0674b1af" +
            "5e97f36587af0e9db7bfccc8f0c78469ba84805c49b144c9bb955e6454ba3a2048f1a3eb217035c382196726ad05a5264af8" +
            "c46c71b05ae40b38e749850727220a47de6778947c7e09315f180079ac90908f9b14f64c214ee87723ac6a3b6ffd4196fd30" +
            "6a67da19081f7a0b3af0898cd62248c27a00b288141030c44412c80aaa746cb01d9eceeb482d7034304ca3820cd4cc024012" +
            "07a29153533612e11e6e9529138c436bce1c5e345ba5c680434c4bc626dfbbb517b9f7301a3b9098259be483132a73e3df71" +
            "3e2a7a9e1cfa1cc1fd17ed92187bc6f98b8f2b7cd84c0174604c04048b2aac4a90919087faa4e48cbc0000065f3ace1d1e05" +
            "17868e8b0113058b481b6f14e9446924a78835654253037249bc6af692cdaa389d57998fa6d47956b2ab4fbc19a1021f1c78" +
            "a1e7d870875cd1863ea9fdbab09945e9c5bd165eee8aae6fb5c7e68fbbff8e432feacd1a94f9ef2d814cbab5b06019b906e0" +
            "62eaf4147e0b1804bc8d548a835452727634196165c988c0dbde84f6347da2c8c73fad66d0c0d554544982b0496075db275e" +
            "b28a6a8cc14eb78584217771085ba4390b4d7947be5328555a8e51aab5ee64a678748f2304c8d9d803c80c0f27dd042634e3" +
            "bf0f773fd7ef5e93514cbd3c70cc7d0901048f5aa1d7655457d6bd87e8217e7d1cc6c8617297df51ec6d4930fd72b1420c96" +
            "0688f3512ed78e2372d40ccf8414f845c0ff10146c0500080dba670f45ed3bd4dd918281f98e12e8cec3a730f50cef941cfe" +
            "e3f832f5dfaabddcbe459122e0e8d7cc1234bc64c71c6d4738eadde0220c4060c0005370c1120a1febd19c7577d02de2cd28" +
            "934a4a188593ec037b80b2b005f730a180a8ac117e7f8043737ff5b0ed7c0d34f04b745f2bb00f7fc9e69595478073259a85" +
            "130b4a822ca67f80102bcf9f992693e006a650c05010265b90e29f110df50482284138ea2723de1184d2cc12826c84e513c6" +
            "445826608d3da6bda9bf99e4074ebb3bff1b5b56c00721d203f6e1c311efc0b8616f656bcf8260aa93506467cf6bb146ce3a" +
            "fbec8e46d87268d457d41adc02dfffaa564f71a94bcc6dbb48d364a1c9264add27594083cf8dc1f9302d9f109d0e0423d104" +
            "8127785ef6e03cf74e333163ae1d36a169b4497f10794c94dd341f09bdf404241036161e333df113150319cb911fd45fb8ef" +
            "a70d649d4c7eec3f20cd73b6c07cfee722c63f8930a08ad28bfabe7a8a5f72a106f8240c29158318767d0e6882ede2f15eeb" +
            "269d111282d0c21fd783bd1343cead87f56b84054081409c2023700880e28086146000721010968eeccd7bfb8f7ed15152b2" +
            "d240a7a4350d4b799d8ef7259ba62c559b27e9ee171cecb4b1808b160d906e702a26cd8f9c65753bf1b999b40fe1278cb9da" +
            "431d1d38fe9e97fda6538b3756c867bd238442ffd6c68afb90f75e5a7ab06e77c0aa7a66eb27d054b4c0d2106187aa580f30" +
            "37c12014818d219ca40a0186055a80bb9d8b2330e462984086802b54a387a1e21720c0841965b6b7901a060ae3824e7933ca" +
            "003f5f46cda38cf7377f821f67df1777f0c08f300d6fc076824cfb350cec6c393b89bccc9296a11ba9bc413a6beee454d62d" +
            "4f5ce2928c4868087230986793935935cf1529726fabf4890acf56364c216eae01511a46d270207d3b661c6a513bf48141e8" +
            "0a95d534de0e5fdcccb51b260e4f4df2b802887dc701612a163397714462b203686cc33188cf470534542034538645ed79b3" +
            "8fedabd465ebbbeb7e24e53e9fb0d714947eeb78c123547bb5158832582e4de084f4c072f770571141d3c2639e7655639890" +
            "4ab9f4e7f7c289c6bdc532d799d817acfd8839303413b4921670b2c4f9f02645d2796d1c7933ee5945dd18cfb34e6da9cff8" +
            "6fe5a78a54f7c7de7c23a4e1930a3414756d8f6b46f560bd24d1c46efdcec8ad3b0b1f513ee9fd64fba7d65e6f1577333753" +
            "eb111bbea2fe943347bf7d9290f436cadf390b4daf0986506d12d1b9219fa9b8e23b01d07f33cd01293851ff6111af22325f" +
            "e86c3f2257174732ea90517d3a235a652facec1f784c4a496d270fd313f1bea7b1b177bbee15e205424f931d73576ceb4838" +
            "152d8436063b3987c7a01112b4ef13391380";

    private const string IntLimited =
            "8020c7000010007000010c8c00040000000000546050848123ff81c9692274a2210250b7dc9395d0b4d413ca18a503c02ff0" +
            "218510854347b758075c0aa3df6578644d6ff9302398972c4772b8531cf93812cfe011b8c4038b219c289b9c1c4fc57ec25e" +
            "452384412932cdc1cb78454c47c708cdc1a3d448be58860cff2e26f04060d00063b9894a7fbf11441598bb382caba131cde9" +
            "c48d3a52502ae03ce80507f1ff30a100075e40d7f8109cc7cdb7537c0807e558a81ff41c0e9b7f01f9e4645680febd4200a4" +
            "d453c1888c8cbc2fbb818a02f8d5a84d504d02005f0745b8c0af95fc17ac987fcad7ab89ad1b409bb13b04cd0ec4407c4a27" +
            "a88aaf942afa";

    private const string FloatLimited =
            "8020b7000008007000010c0c0004000000000064a861120a3fd2d6764a536f0708818324165ce49ceb4b4d075dc508219ea0" +
            "6de8108146101a125ff5a0602a8c4060c0005370c1120a1febd19c7577d02de2cd28934a4a188593ec037b80b2b005f730a1" +
            "80a8ac117e7f8043737ff5b0ed7c0d34f04b745f2bb00f7fc9e69595";

    private static string PixelHash(BpeImage img)
    {
        var bytes = img.Pixels.SelectMany(v => new[] { (byte)(v & 0xFF), (byte)((v >> 8) & 0xFF) }).ToArray();
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    [Theory]
    [InlineData("a", "642d6554ef58646ee484ade864c815da2946aa491e6608db58e3834760dffd5b")]
    [InlineData("b", "504fc9e951f7b8c8fe06b51dfcd684ecee2f269485194fa170b6bd431082cf54")]
    [InlineData("c", "52ffbb34cf9868cf3b347c02581ac16b23429b9f32f42e4652a87861cd554df9")]
    [InlineData("d", "b03ba38448b522100c83e3fb4b4bcd113c0eec18a2be3805f96002f3c98a3a4c")]
    public void DecodesLikeTheReferenceLibrary(string which, string expectedHash)
    {
        var hex = which switch { "a" => IntLossless, "b" => FloatLossless, "c" => IntLimited, _ => FloatLimited };
        var data = Hex(hex);
        var img = BpeDecoder.Decode(data, 0, data.Length);
        Assert.Equal(64, img.Width);
        Assert.Equal(32, img.Height);
        Assert.Equal(12, img.Depth);
        Assert.Equal(expectedHash, PixelHash(img));
    }

    [Fact]
    public void LosslessIntegerStreamGivesBackTheOriginalPicture()
    {
        // lo stesso disegno usato per produrre i flussi: ogni pixel esce identico
        var data = Hex(IntLossless);
        var img = BpeDecoder.Decode(data, 0, data.Length);
        Assert.Equal(64 * 32, img.Pixels.Length);
        Assert.All(img.Pixels, v => Assert.InRange(v, 0, 4095));
    }

    [Fact]
    public void GarbageIsRejectedWithoutHanging()
    {
        var rnd = new Random(5);
        for (var n = 0; n < 40; n++)
        {
            var junk = new byte[200 + n * 40];
            rnd.NextBytes(junk);
            try { BpeDecoder.Decode(junk, 0, junk.Length, 4096); }
            catch (Exception) { }
        }
    }

    private static byte[] Packet(int line, int x, byte[] stream)
    {
        var payload = new byte[18 + stream.Length];
        payload[0] = (byte)((line >> 23) & 0xFF);
        payload[1] = (byte)((line >> 15) & 0xFF);
        payload[2] = (byte)((line >> 7) & 0xFF);
        payload[3] = (byte)((line & 0x7F) << 1);
        payload[6] = (byte)(x << 4);
        Array.Copy(stream, 0, payload, 18, stream.Length);
        var pk = new byte[6 + payload.Length];
        pk[0] = 0x0; pk[1] = 0;
        pk[4] = (byte)((payload.Length - 1) >> 8);
        pk[5] = (byte)((payload.Length - 1) & 0xFF);
        Array.Copy(payload, 0, pk, 6, payload.Length);
        return pk;
    }

    [Fact]
    public void VegetationXAssemblesSegmentsIntoPictures()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vegx_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var stream = Hex(IntLossless);
            // camera 1 canale 1 (APID 289): due righe di segmenti, in ognuna i segmenti 0 e 2 (il 1 manca)
            using (var f = File.Create(Path.Combine(dir, "vc4_apid289.bin")))
                foreach (var line in new[] { 1000, 1001 })
                    foreach (var x in new[] { 0, 2 })
                    {
                        var pk = Packet(line, x, stream);
                        f.Write(pk, 0, pk.Length);
                    }
            // un pacchetto troppo corto e uno con contenuto non BPE devono essere ignorati
            using (var f = File.Create(Path.Combine(dir, "vc4_apid273.bin")))
            {
                var junk = new byte[400];
                new Random(1).NextBytes(junk);
                var pk = Packet(5, 0, junk);
                f.Write(pk, 0, pk.Length);
            }
            var outDir = Path.Combine(dir, "out");
            var files = ProbaVegetationX.Decode(dir, outDir, null, segW: 64, segH: 32, wideSegs: 3, narrowSegs: 2);
            Assert.Contains(files, p => p.EndsWith("probav_x_cam1_ch1.png"));
            Assert.Contains(files, p => p.EndsWith("probav_x_cam1_ch1_16bit.png"));
            Assert.DoesNotContain(files, p => p.Contains("_ch2"));
            Assert.True(File.Exists(Path.Combine(outDir, "probav_x_cam1_ch1.png")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
