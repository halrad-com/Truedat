using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Truedat
{
    /// <summary>
    /// <c>--fixup</c> with no store renames a codec an earlier build labeled <c>other</c> (.asf, AIFF and WavPack before
    /// chromaFold 4) from the type the entry already records, as the README promises. The fixup reads the catalog as a raw
    /// document, which the catalog parser's relabel never sees, so until 2026-12-07 an entry with nothing else to fix stayed
    /// <c>other</c> and the run said nothing needed changing. Drives the real exe for the CLI half.
    /// </summary>
    internal static class FixupRelabelSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("--fixup with no store renames a codec an earlier build labeled 'other'");
            TestDocument(assert);
            TestCli(assert);
        }

        static JsonObject Entry(string codec, string? codecRaw)
        {
            var fp = new JsonObject { ["audioHead64kMd5"] = new string('0', 32), ["fileSize"] = 1000, ["pathTail"] = "x", ["durationMs"] = 200000,
                                      ["sampleRate"] = 44100, ["channels"] = 2, ["codec"] = codec };
            if (codecRaw != null) fp["codecRaw"] = codecRaw;
            fp["bitrate"] = 320;
            return new JsonObject { ["artist"] = "Fixture", ["title"] = "t", ["fingerprint.v1"] = fp };
        }

        static string? Codec(JsonObject entry, string name = "codec") => (entry["fingerprint.v1"] as JsonObject)?[name]?.GetValue<string>();

        static void TestDocument(Action<bool, string> assert)
        {
            var asf = Entry("other", "taglib/asf");
            var unnamed = Entry("other", "taglib/xyz");
            var named = Entry("mp3", null);
            assert(Program.RelabelCodecDom(asf) && Codec(asf) == "wma" && Codec(asf, "codecRaw") == "taglib/asf",
                "fixup-relabel: an entry labeled 'other' whose recorded type is named takes the name and keeps codecRaw");
            assert(!Program.RelabelCodecDom(unnamed) && Codec(unnamed) == "other", "fixup-relabel: a type still unnamed stays 'other'");
            assert(!Program.RelabelCodecDom(named) && Codec(named) == "mp3", "fixup-relabel: a named codec is left as it is");
            assert(!Program.RelabelCodecDom(new JsonObject { ["title"] = "no fingerprint" }), "fixup-relabel: an entry with no fingerprint block is left alone");
        }

        static void TestCli(Action<bool, string> assert)
        {
            var exe = typeof(Program).Assembly.Location;
            var root = Path.Combine(SelfTestTemp.Root, "fixup-relabel-" + Guid.NewGuid().ToString("N"));
            var lib = Path.Combine(root, "Library");
            var music = Path.Combine(root, "music");
            Directory.CreateDirectory(lib); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.asf"), b = Path.Combine(music, "b.dat");
            File.WriteAllBytes(a, new byte[16]); File.WriteAllBytes(b, new byte[16]);
            string Track(int id, string location) =>
                "\t\t<key>" + id + "</key>\n\t\t<dict>\n\t\t\t<key>Track ID</key><integer>" + id + "</integer>\n"
                + "\t\t\t<key>Name</key><string>t" + id + "</string>\n\t\t\t<key>Total Time</key><integer>200000</integer>\n"
                + "\t\t\t<key>Location</key><string>" + new Uri(location).AbsoluteUri + "</string>\n\t\t</dict>\n";
            var xml = Path.Combine(lib, "iTunes Music Library.xml");
            File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Tracks</key>\n\t<dict>\n"
                + Track(1, a) + Track(2, b) + "\t</dict>\n</dict>\n</plist>\n");
            var catalog = Path.Combine(lib, "mbxmoods.json");
            var doc = new JsonObject
            {
                ["version"] = "1.0", ["trackCount"] = 2,
                ["tracks"] = new JsonObject { [a] = Entry("other", "taglib/asf"), [b] = Entry("other", "taglib/xyz") },
            };
            File.WriteAllText(catalog, doc.ToJsonString());

            var output = ListRecordSelfTest.RunChild(exe, lib, "--no-config --fixup \"" + xml + "\" --no-store", out int exit);
            var after = JsonNode.Parse(File.ReadAllText(catalog))!["tracks"]!.AsObject();
            assert(exit == 0 && output.Contains("Relabeled:"), $"fixup-relabel: a fixup with nothing else to do reports the rename (exit {exit})");
            assert(Codec((JsonObject)after[a]!) == "wma" && Codec((JsonObject)after[a]!, "codecRaw") == "taglib/asf",
                "fixup-relabel: the .asf entry is written back as wma, codecRaw kept");
            assert(Codec((JsonObject)after[b]!) == "other", "fixup-relabel: the entry whose type is still unnamed stays 'other'");

            var again = ListRecordSelfTest.RunChild(exe, lib, "--no-config --fixup \"" + xml + "\" --no-store", out int exit2);
            assert(exit2 == 0 && !again.Contains("Relabeled:") && again.Contains("no changes needed"),
                "fixup-relabel: a second fixup finds nothing to rename and writes nothing");
        }
    }
}
