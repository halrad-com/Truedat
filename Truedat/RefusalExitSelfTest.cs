using System;
using System.IO;

namespace Truedat
{
    /// <summary>A run that is refused ends with exit 2, through the real command line. Exit 1 is left for a bug in truedat.</summary>
    internal static class RefusalExitSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("A refused run ends with exit 2, never 1");
            var dir = Path.Combine(SelfTestTemp.Root, "refusal-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { Cases(assert, dir); }
            catch (Exception ex) { assert(false, $"refusal: threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static string Q(string s) => "\"" + s + "\"";

        static void Cases(Action<bool, string> assert, string dir)
        {
            string exe = ExecutableHost.CurrentExecutablePath;
            string P(string name) => Path.Combine(dir, name);
            string catalog = P("mbxmoods.json"), other = P("other.json"), noCatalog = P("none.json"), broken = P("broken.json");
            const string Tracks = "{\"version\":\"1.0\",\"trackCount\":1,\"tracks\":{\"D:\\\\m\\\\a.wav\":{\"bpm\":100.5,\"valence\":0.5,\"arousal\":0.5,\"lastModified\":\"2026-05-01T00:00:00Z\"}}}";
            File.WriteAllText(catalog, Tracks);
            File.WriteAllText(other, Tracks);
            File.WriteAllText(broken, "{}");
            string list = P("list.txt"), emptyList = P("empty.txt"), noList = P("no-list.txt"), sound = P("in.wav"), folder = P("folder");
            File.WriteAllText(list, P("a.wav") + "\n");
            File.WriteAllText(emptyList, "");
            File.WriteAllText(sound, "RIFF");
            Directory.CreateDirectory(folder);
            // A second library, whose review list cannot be read.
            var led = P("led"); Directory.CreateDirectory(led);
            string ledCatalog = Path.Combine(led, "mbxmoods.json");
            File.WriteAllText(ledCatalog, Tracks);
            File.WriteAllText(Path.Combine(led, ReviewLedger.FileName), "not a review list");
            // A third library with a catalog that holds no tracks, and no store yet.
            var bare = P("bare"); Directory.CreateDirectory(bare);
            string bareCatalog = Path.Combine(bare, "mbxmoods.json");
            File.WriteAllText(bareCatalog, "{\"version\":\"1.0\",\"trackCount\":0,\"tracks\":{}}");
            // Files a merge cannot read as a catalog.
            string notJson = P("not-json.json"), list1 = P("array.json"), tracksList = P("tracks-array.json"), cut = P("cut.json"), twice = P("twice.json");
            File.WriteAllText(notJson, "not a catalog");
            File.WriteAllText(list1, "[]");
            File.WriteAllText(tracksList, "{\"tracks\":[]}");
            File.WriteAllText(cut, Tracks.Substring(0, Tracks.Length / 2));
            File.WriteAllText(twice, "{\"tracks\":{\"a\":{},\"a\":{}}}");
            string Merge(string source) => $"--no-config --no-store --merge-moods --merge-source {Q(catalog)} --merge-source {Q(source)} --merge-output {Q(P("merged.json"))}";
            string rules = P("mbxmoods-exclude.json"), read = $"--no-store --moods {Q(catalog)}";

            int refused = Failure.ExitFor(Failure.Kind.Refused);
            var cases = new (string What, string Args, int Want)[]
            {
                // What was typed
                ("a number that is not one", "--no-config --long-track-mins x", refused),
                ("--max-duration 0", "--no-config --max-duration 0", refused),
                ("a flag that does not exist", "--no-config --no-such-flag", refused),
                ("--budget with no duration", $"--no-config --budget banana --stats {read}", refused),
                ("--refresh-smfm with --no-smfm", $"--no-config --refresh-smfm --no-smfm --stats {read}", refused),
                ("--file-list with --analyze-file", $"--no-config --file-list {Q(list)} --analyze-file {Q(sound)} {read}", refused),
                ("--folder with --file-list", $"--no-config --folder {Q(folder)} --file-list {Q(list)} {read}", refused),
                ("--chunk 3/2", $"--no-config --chunk 3/2 --stats {read}", refused),
                ("--chunk beside a verb that is not a scan", $"--no-config --chunk 1/2 --stats {read}", refused),
                ("--hash-only with no --level", $"--no-config --hash-only --file-list {Q(list)} --output {Q(P("h.ndjson"))}", refused),
                ("--hash-only with no --file-list", $"--no-config --hash-only --level stream --output {Q(P("h.ndjson"))}", refused),
                ("--hash-only with no --output", $"--no-config --hash-only --level stream --file-list {Q(list)}", refused),
                ("--hash-only with a list that is not there", $"--no-config --hash-only --level stream --file-list {Q(noList)} --output {Q(P("h.ndjson"))}", refused),
                ("--hash-only with an empty list", $"--no-config --hash-only --level stream --file-list {Q(emptyList)} --output {Q(P("h.ndjson"))}", refused),
                ("--transcode of a file that is not there", $"--no-config --transcode {Q(P("no.wav"))} --transcode-out {Q(P("o.flac"))}", refused),
                ("--transcode with no --transcode-out", $"--no-config --transcode {Q(sound)}", refused),
                ("--transcode beside another verb", $"--no-config --transcode {Q(sound)} --transcode-out {Q(P("o.flac"))} --stats", refused),
                ("--convert-dir of a folder that is not there", $"--no-config --convert-dir {Q(P("no-folder"))}", refused),
                ("--convert-dir beside another verb", $"--no-config --convert-dir {Q(folder)} --stats", refused),
                ("--merge-moods with one source", $"--no-config --merge-moods --merge-source {Q(catalog)}", refused),
                ("--merge-moods with no output", $"--no-config --merge-moods --merge-source {Q(catalog)} --merge-source {Q(other)}", refused),
                ("--merge-moods with a source that is not there", $"--no-config --no-store --merge-moods --merge-source {Q(catalog)} --merge-source {Q(noCatalog)} --merge-output {Q(P("merged.json"))}", refused),
                ("--merge-moods with a source that is not a catalog", $"--no-config --no-store --merge-moods --merge-source {Q(catalog)} --merge-source {Q(broken)} --merge-output {Q(P("merged.json"))}", refused),
                ("--merge-moods with a source that is not JSON", Merge(notJson), refused),
                ("--merge-moods with a source that is a list", Merge(list1), refused),
                ("--merge-moods with a source whose tracks are a list", Merge(tracksList), refused),
                ("--merge-moods with a source that is cut short", Merge(cut), refused),
                ("--merge-moods with a source that names a track twice", Merge(twice), refused),
                ("--merge-moods into a store with a source that is not JSON", $"--no-config --store {Q(Path.Combine(led, "truedat.db"))} --merge-moods --merge-source {Q(ledCatalog)} --merge-source {Q(notJson)} --merge-output {Q(ledCatalog)}", refused),
                ("--inspect of a file that is not there", $"--no-config --inspect {Q(P("no.flac"))}", refused),
                ("--config with a key and no value", "--config long-track-mins", refused),
                ("--config with a key that does not exist", "--config no-such-key 1", refused),

                // A list scan
                ("--file-list with a list that is not there", $"--no-config --file-list {Q(noList)} {read}", refused),
                ("--file-list with an empty list", $"--no-config --file-list {Q(emptyList)} {read}", refused),
                ("--file-list with a review list that cannot be read", $"--no-config --no-store --file-list {Q(list)} --moods {Q(ledCatalog)}", refused),

                // A catalog that is not there
                ("--stats", $"--no-config --no-store --stats --moods {Q(noCatalog)}", refused),
                ("--duplicates with a library that is not there", $"--no-config --no-store --duplicates {Q(P("no-library.xml"))}", refused),
                ("--list-speech", $"--no-config --no-store --list-speech --moods {Q(noCatalog)}", refused),
                ("--list-smfm", $"--no-config --no-store --list-smfm --moods {Q(noCatalog)}", refused),
                ("--list-formats", $"--no-config --no-store --list-formats --moods {Q(noCatalog)}", refused),
                ("--snapshot", $"--no-config --no-store --snapshot {Q(P("s.zip"))} --moods {Q(noCatalog)}", refused),
                ("--compact", $"--no-config --no-store --compact {Q(Path.Combine(P("no-folder"), "mbxmoods.json"))}", refused),

                // The store
                ("--store-summary of a library with no store", $"--no-config --store-summary {read}", refused),
                ("--store-summary of a store that is not there", $"--no-config --store-summary --store {Q(P("no.db"))}", refused),
                ("--browse of a store that is not there", $"--no-config --browse --store {Q(P("no.db"))}", refused),
                ("--tag-matrix of a store that is not there", $"--no-config --tag-matrix {Q(P("m.csv"))} --store {Q(P("no.db"))}", refused),
                ("a catalog verb with a store named and nothing in the store or the catalog", $"--no-config --store {Q(Path.Combine(bare, "truedat.db"))} --moods {Q(bareCatalog)} --strip-smfm", refused),
                ("--purge with no store", $"--no-config --purge tags {read}", refused),
                ("--store-export of a store that is not there", $"--no-config --store-export {Q(P("x.json"))} --store {Q(P("no.db"))}", refused),
                ("--store-import of a catalog that is not there", $"--no-config --store-import --store {Q(P("new.db"))} --moods {Q(noCatalog)}", refused),
                ("--store-vacuum with a page size that is not a number", $"--no-config --store-vacuum --page-size banana --store {Q(P("no.db"))}", refused),

                // Rules and review
                ("--prune-excluded with --no-exclusions", $"--no-config --prune-excluded --no-exclusions {read}", refused),
                ("--prune-entry of a path the catalog does not have", $"--no-config --dry-run --prune-entry {Q("D:\\m\\not-here.wav")} --prune-entry {Q("D:\\m\\a.wav")} {read}", refused),
                ("--apply-exclusions with a file that is not there", $"--no-config --apply-exclusions {Q(P("no-decisions.json"))} --exclusions {Q(rules)}", refused),
                ("--apply-exclusions with a file that is not a decisions document", $"--no-config --apply-exclusions {Q(broken)} --exclusions {Q(rules)}", refused),
                ("--preview with a library that is not there", $"--no-config --preview {Q(P("no-library.xml"))}", refused),
                ("--list-review with a review list that cannot be read", $"--no-config --no-store --list-review --moods {Q(ledCatalog)}", refused),

                // A check that finished and did not find what it looked for
                ("--verify-coverage with no receipts", $"--no-config --no-store --verify-coverage --moods {Q(catalog)}", Program.VerifyFoundExit),
            };
            foreach (var (what, args, want) in cases)
            {
                var log = ListRecordSelfTest.RunChild(exe, dir, args, out int exit);
                assert(exit == want, $"refusal: {what} ends with exit {want} (exit {exit}){(exit == want ? "" : " " + Tail(log))}");
            }
            assert(File.ReadAllText(catalog) == Tracks && File.ReadAllText(ledCatalog) == Tracks, "refusal: none of them changed the catalog");
            assert(!File.Exists(P("merged.json")), "refusal: a merge that is refused writes no catalog");
            assert(Program.XmlNotFoundRefuses(false, false, false, false, false, duplicates: true) && !Program.XmlNotFoundRefuses(false, false, false, false, false),
                "refusal: --duplicates with nothing typed and no library found is refused, and a bare truedat is not");
        }

        static string Tail(string log)
        {
            log = log.Trim().Replace("\r", "").Replace("\n", " | ");
            return log.Length > 300 ? log.Substring(log.Length - 300) : log;
        }
    }
}
