using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Jelto;

const string Key = "prd_conform001";
const string Pin = "1788134400000";
const string Closed = "http://127.0.0.1:1/v1/e";
const string MondayEveningLA = "1793671200000"; // 2026-11-03T02:00Z, 18:00 the day before in Los Angeles
const string TuesdayMorningLA = "1793725200000"; // 17:00Z the same UTC day, 09:00 there
if (args.Contains("--exit-child"))
{
    JeltoClient.Initialize(Key);
    return 0;
}
// The zone of the machine running the tests must not decide the local day.
Environment.SetEnvironmentVariable("TZ", "UTC");
var failures = 0;
var tests = new (string Name, Action Run)[] {
    ("pre-init has no storage or identity", () => {
        using var box = new Box(); box.Sdk.Track("x"); box.Sdk.SetProps(new Dictionary<string,string>{{"license","paid"}});
        Check(box.Sdk.InstallId == "", "pre-init id"); Check(Events(box.Sdk).Length == 0, "pre-init queue");
        Check(!Directory.Exists(box.Path), "pre-init writes");
    }),
    ("lifecycle, persistent identity, daily heartbeat and reset", () => {
        using var server = new Server();
        using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key, "desktop");
        var id = box.Sdk.InstallId; Check(Guid.Parse(id).Version() == 4, "UUIDv4");
        box.Sdk.Advance(3000); Check(server.Requests.Count() == 1, "initial flush");
        Check(server.Requests.First().GetProperty("e")[0].GetProperty("a").GetString() == "desktop", "slug");
        box.Sdk.SetProps(new Dictionary<string,string>{{"license","paid"}}); box.Sdk.Advance(0);
        box.Sdk.Track("old_identity"); box.Sdk.Reset();
        Check(box.Sdk.InstallId != id, "reset rotates"); Check(!Events(box.Sdk).Any(e => e.GetProperty("n").GetString() == "old_identity"), "reset clears");
        Check(State(box.Sdk).GetProperty("install_props").GetProperty("license").GetString() == "paid", "reset keeps properties");
        var rotated = box.Sdk.InstallId; box.Sdk.Dispose();
        using var resumed = new Engine(box.Path, server.Url, Pin); resumed.Initialize(Key); Check(resumed.InstallId == rotated, "restart identity");
        resumed.Advance(3000); Check(State(resumed).GetProperty("last_heartbeat_day").GetString() == Wire.Decimal(BigInteger.Parse(Pin, CultureInfo.InvariantCulture) / 86400000), "day index");
    }),
    ("a running engine sends the new UTC day's heartbeat without another init or exit (C3b)", () => {
        using var server = new Server();
        using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key);
        box.Sdk.Advance(3000); Check(server.Requests.Count() == 1, "first day's batch");
        box.Sdk.Advance(86400000); Check(server.Requests.Count() == 2, "rollover heartbeat waited for exit");
        var rollover = server.Requests.Last().GetProperty("e");
        Check(rollover.GetArrayLength() == 1 && rollover[0].GetProperty("n").GetString() == "heartbeat", "rollover batch");
        Check(rollover[0].GetProperty("t").GetRawText() == "1788220803000", "rollover instant");
        Check(State(box.Sdk).GetProperty("last_heartbeat_day").GetString() == "20697", "rollover day");
        box.Sdk.Advance(3000); Check(server.Requests.Count() == 2, "same day sent a second heartbeat");
    }),
    ("immediate install deadline and queued event survive relaunch", () => {
        using var server = new Server();
        using var box = new Box(pin: Pin); box.Sdk.Initialize(Key); box.Sdk.Advance(0);
        Check(State(box.Sdk).GetProperty("install_due_at").GetString() == Pin, "install deadline has an offset");
        var install = Events(box.Sdk).Single(e => e.GetProperty("n").GetString() == "install");
        Check(!State(box.Sdk).GetProperty("install_claimed").GetBoolean(), "install claimed before 202");
        box.Sdk.Dispose(); // the offline termination attempt must retain the queued install
        using var resumed = new Engine(box.Path, server.Url, "1788159600000"); resumed.Initialize(Key);
        Check(State(resumed).GetProperty("install_due_at").GetString() == Pin, "relaunch redrew install deadline");
        Check(Events(resumed).Single(e => e.GetProperty("n").GetString() == "install").GetProperty("id").GetString() == install.GetProperty("id").GetString(), "relaunch replaced queued install");
        resumed.Advance(3000);
        Check(State(resumed).GetProperty("install_claimed").GetBoolean(), "202 did not claim install");
        Check(server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Count(e => e.GetProperty("n").GetString() == "install") == 1, "install sent twice");
    }),
    ("initial automatic events precede tracks admitted before bootstrap", () => {
        using var box = new Box(pin: Pin);
        // Force the scheduling that exposed C6 on Windows: all caller events
        // arrive before the asynchronous bootstrap can create its claim.
        lock (AdmissionGate(box.Sdk)) {
            box.Sdk.Initialize(Key);
            for (var i = 0; i < 1500; i++) box.Sdk.Track("x" + i);
        }
        box.Sdk.Advance(0);
        var names = Events(box.Sdk).Select(e => e.GetProperty("n").GetString()).ToArray();
        Check(names.SequenceEqual(Enumerable.Range(500, 1000).Select(i => "x" + i)), "late automatic event displaced a newer caller event");
    }),
    ("install origin enum and default appear only on the claim", () => {
        Action<string, string?, string?, InstallOrigin> publicInit = JeltoClient.Initialize;
        Check(publicInit is not null, "public initialization origin argument");
        foreach (var (origin, expected) in new[]{(InstallOrigin.New,"new"),(InstallOrigin.Existing,"existing"),(InstallOrigin.Unknown,"unknown"),((InstallOrigin)99,"unknown")}) {
            using var server = new Server(); using var box = new Box(server.Url, Pin);
            box.Sdk.Initialize(Key, installOrigin: origin);
            box.Sdk.SetProps(new Dictionary<string,string>{{"install_origin","new"},{"license","paid"}});
            box.Sdk.Advance(3000);
            Check(State(box.Sdk).GetProperty("install_origin").GetString() == expected, "wrong captured origin");
            Check(State(box.Sdk).GetProperty("install_due_at").GetString() == Pin, "origin changed immediate timing");
            var events = server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).ToArray();
            var claim = events.Single(e => e.GetProperty("n").GetString() == "install");
            Check(claim.GetProperty("props").GetProperty("install_origin").GetString() == expected, "wire origin");
            Check(claim.GetProperty("props").EnumerateObject().Count() == 1, "claim leaked heartbeat properties");
            Check(events.Where(e => e.GetProperty("n").GetString() == "heartbeat").All(e => !e.TryGetProperty("props", out var props) || !props.TryGetProperty("install_origin", out _)), "heartbeat leaked origin");
        }
        using var omitted = new Box(pin: Pin); omitted.Sdk.Initialize(Key);
        Check(State(omitted.Sdk).GetProperty("install_origin").GetString() == "unknown", "omitted origin should be unknown");
        Check(Wire.Props("heartbeat", new Dictionary<string,object?>{{"install_origin","new"}}, _ => {}) is null, "track heartbeat accepts origin");
        Check(Wire.Props("install", new Dictionary<string,object?>{{"install_origin","yesterday"}}, _ => {}) is null, "invalid origin accepts arbitrary text");
    }),
    ("queued install origin survives retries relaunch and changed initialization", () => {
        using var server = new Server { Status=503, RetryAfter="3" };
        using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key, installOrigin: InstallOrigin.Existing);
        var id = box.Sdk.InstallId; box.Sdk.Advance(3000);
        var before = server.Requests.First().GetProperty("e").EnumerateArray().Single(e => e.GetProperty("n").GetString() == "install").GetRawText();
        box.Sdk.Initialize(Key, installOrigin: InstallOrigin.New);
        Check(State(box.Sdk).GetProperty("install_origin").GetString() == "existing", "repeat init rewrote origin");
        box.Sdk.Dispose();
        using var resumed = new Engine(box.Path, server.Url, "1788134403000"); resumed.Initialize(Key, installOrigin: InstallOrigin.New);
        Check(resumed.InstallId == id, "relaunch changed identity");
        Check(State(resumed).GetProperty("install_origin").GetString() == "existing", "relaunch rewrote origin");
        server.Status=202; resumed.Advance(10000);
        var claims = server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Where(e => e.GetProperty("n").GetString() == "install").ToArray();
        Check(claims.Length >= 2 && claims.All(e => e.GetRawText() == before), "claim changed during retry");
    }),
    ("legacy pending claim omission remains unknown without reclassification", () => {
        using var server = new Server(); using var box = new Box(pin: Pin);
        var id = Guid.NewGuid().ToString("D");
        using (var storage = new Storage(box.Path, _ => {})) {
            Check(storage.Open(), "legacy storage open");
            Check(storage.Save(new State { InstallId=id, InstallDueAt=Pin, LastHeartbeatDay=Wire.Decimal(BigInteger.Parse(Pin, CultureInfo.InvariantCulture)/86400000) }), "legacy state save");
            Check(storage.Sync([EventRecord.Create("install",Pin,"{}"u8.ToArray())],true), "legacy queue save");
        }
        var statePath = System.IO.Path.Combine(box.Path,"state.json");
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(statePath))!.AsObject(); legacy.Remove("InstallOrigin");
        File.WriteAllText(statePath, legacy.ToJsonString());
        using var resumed = new Engine(box.Path, server.Url, Pin); resumed.Initialize(Key, installOrigin: InstallOrigin.New);
        Check(resumed.InstallId == id, "legacy state rotated identity");
        Check(State(resumed).GetProperty("install_origin").GetString() == "unknown", "legacy recaptured host hint");
        resumed.Advance(3000);
        var claim = server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Single(e => e.GetProperty("n").GetString() == "install");
        Check(!claim.TryGetProperty("props", out _), "legacy queued claim changed its omitted origin");
    }),
    ("reset uses unknown while disable permits a new host hint", () => {
        using var server = new Server(); using var box = new Box(server.Url, Pin);
        box.Sdk.Initialize(Key, installOrigin: InstallOrigin.New); var id = box.Sdk.InstallId;
        box.Sdk.Reset();
        Check(box.Sdk.InstallId != id, "reset did not rotate identity");
        Check(State(box.Sdk).GetProperty("install_origin").GetString() == "unknown", "reset reused new origin");
        box.Sdk.Advance(3000);
        var claims = server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Where(e => e.GetProperty("n").GetString() == "install").ToArray();
        Check(claims.Length == 1 && claims[0].GetProperty("props").GetProperty("install_origin").GetString() == "unknown", "reset reassigned the old queued claim");
        box.Sdk.Disable(); box.Sdk.Initialize(Key, installOrigin: InstallOrigin.Existing);
        Check(State(box.Sdk).GetProperty("install_origin").GetString() == "existing", "disable/reinitialize did not capture origin");
    }),
    ("disable during initialization cannot restore identity", () => {
        for (var i = 0; i < 5; i++)
        {
            using var box = new Box(pin: Pin);
            box.Sdk.Initialize(Key);
            box.Sdk.Disable();
            Check(box.Sdk.InstallId == "", "bootstrap restored disabled identity");
            Check(!Directory.Exists(box.Path) || !Directory.EnumerateFileSystemEntries(box.Path).Any(), "bootstrap restored disabled files");
        }
    }),
    ("immediate track after reinitialization uses the new app metadata", () => {
        using var server = new Server(); using var box = new Box(server.Url, Pin, appVersion: "release A");
        box.Sdk.Initialize(Key, "first"); _ = box.Sdk.InstallId; box.Sdk.Disable();
        // Hold admission so the worker cannot bootstrap until both public calls finish.
        lock (AdmissionGate(box.Sdk)) {
            box.Sdk.Initialize(Key, "second"); box.Sdk.Track("reopened");
        }
        box.Sdk.Advance(6000);
        var reopened = server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Single(e => e.GetProperty("n").GetString() == "reopened");
        Check(reopened.GetProperty("a").GetString() == "second", "track retained metadata from the disabled app");
    }),
    ("immediate process exit invokes the public SDK's bounded flush", () => {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jelto-exit-test-" + Guid.NewGuid());
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            if (System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(JeltoClient).Assembly.Location.Replace("Jelto.dll", "Jelto.Tests.dll"));
            start.ArgumentList.Add("--exit-child");
            start.Environment["JELTO_STATE_DIR"] = path;
            start.Environment["JELTO_ENDPOINT"] = "http://127.0.0.1:1/v1/e";
            start.Environment["JELTO_NOW"] = Pin;
            start.Environment["JELTO_DEBUG"] = "0";
            using var child = Process.Start(start)!;
            if (!child.WaitForExit(2000)) { child.Kill(); throw new TimeoutException("process-exit handler exceeded its budget"); }
            Check(child.ExitCode == 0, "process-exit failure: " + child.StandardError.ReadToEnd());
            Check(File.Exists(System.IO.Path.Combine(path, "state.json")), "immediate exit lost initialization");
            Check(child.StandardOutput.ReadToEnd() == "" && child.StandardError.ReadToEnd() == "", "SDK printed without debug");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }),
    ("validation and culture-independent exact numbers", () => {
        using var server = new Server(); using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key); box.Sdk.Advance(0);
        var culture = CultureInfo.CurrentCulture;
        try {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            box.Sdk.Track("numbers", new Dictionary<string,object?>{{"decimal",29.90m},{"double",1.25},{"integer",BigInteger.Parse("9223372036854775808123", CultureInfo.InvariantCulture)},{"truth",true}});
            using var raw = JsonDocument.Parse("{\"raw\":29.90,\"large\":1e999}");
            box.Sdk.Track("raw", raw.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone()));
        } finally { CultureInfo.CurrentCulture = culture; }
        box.Sdk.Track("Bad Name!");
        foreach (var invalid in new object?[]{null, double.NaN, double.PositiveInfinity, new[]{1}, new Dictionary<string,string>()})
            box.Sdk.Track("invalid", new Dictionary<string,object?>{{"x",invalid}});
        box.Sdk.Track("long", new Dictionary<string,object?>{{"x",new string('a',201)}});
        box.Sdk.Track("many", Enumerable.Range(0,21).ToDictionary(i=>"k"+i, i=>(object?)i));
        box.Sdk.Track("purchase"); box.Sdk.Onboarding("bad step", "ok", null); box.Sdk.Track("onboarding:ok", new Dictionary<string,object?>{{"status","bad"}});
        box.Sdk.Onboarding("permissions", "fail", "no_driver");
        box.Sdk.Advance(6000);
        var names = server.Requests.SelectMany(r=>r.GetProperty("e").EnumerateArray()).Select(e=>e.GetProperty("n").GetString()).ToArray();
#pragma warning disable CA1861 // The check runs once per test run; a static field would only move the expected names away from it.
        Check(names.SequenceEqual(new[]{"heartbeat","install","numbers","raw","onboarding:permissions"}), "invalid values leaked: "+string.Join(',',names));
#pragma warning restore CA1861
        var payload = string.Join('\n',server.Bodies); Check(payload.Contains("29.90") && payload.Contains("9223372036854775808123") && payload.Contains("1e999"), "numbers rounded");
    }),
    ("BigInteger clock including negative UTC floor", () => {
        using var server = new Server(); using var box = new Box(server.Url, "-1"); box.Sdk.Initialize(Key);
        Check(State(box.Sdk).GetProperty("last_heartbeat_day").GetString() == "-1", "negative day must floor");
        box.Sdk.Advance(3000); Check(server.Requests.First().GetProperty("e")[0].GetProperty("t").GetRawText() == "-1", "negative t corrected");
        using var far = new Box(server.Url,"922337203685477580812345"); far.Sdk.Initialize(Key); far.Sdk.Advance(3000);
        Check(server.Bodies.Last().Contains("922337203685477580812345"), "clock narrowed");
    }),
    ("shared pending/queued caps and concurrent calls", () => {
        using var box = new Box(pin: Pin); box.Sdk.Initialize(Key); _ = box.Sdk.InstallId;
        Parallel.For(0,10000,i=>box.Sdk.Track("x"+i));
        var small = State(box.Sdk); Check(small.GetProperty("queue").GetProperty("events").GetArrayLength()==1000,"event cap");
        var props = Enumerable.Range(0,20).ToDictionary(i=>"k"+i, i=>(object?)new string('a',200));
        for(var i=0;i<1500;i++) box.Sdk.Track("large"+i,props);
        var state = State(box.Sdk); var queue = state.GetProperty("queue");
        Check(queue.GetProperty("bytes").GetInt32()<=1048576,"byte cap");
        Check(queue.GetProperty("events").GetArrayLength()<1000,"byte cap did not bind");
        Check(queue.GetProperty("events").EnumerateArray().Last().GetProperty("n").GetString()=="large1499","newest missing");
        Check(state.GetProperty("peak_accounted_state_bytes").GetInt32()<=2097152,"state budget");
    }),
    ("corrupt journal and atomic-state recovery", () => {
        using var box = new Box(pin:Pin); box.Sdk.Initialize(Key); var id=box.Sdk.InstallId; box.Sdk.Track("retained"); box.Sdk.Barrier(); box.Sdk.Dispose();
        File.AppendAllText(System.IO.Path.Combine(box.Path,"queue.jsonl"),"invalid-json\n{\"partial\":");
        File.WriteAllText(System.IO.Path.Combine(box.Path,"state.json.tmp"),"interrupted replacement");
        using var restarted=new Engine(box.Path,"http://127.0.0.1:1/v1/e",Pin); restarted.Initialize(Key);
        Check(restarted.InstallId==id,"atomic state replaced by temp"); Check(Events(restarted).Any(e=>e.GetProperty("n").GetString()=="retained"),"journal lost valid prefix");
        restarted.Disable(); Check(!Directory.EnumerateFileSystemEntries(box.Path).Any(),"disable left recovery files");
    }),
    ("corrupt identity cannot reassign old queued events", () => {
        using var box = new Box(pin:Pin); box.Sdk.Initialize(Key); var id=box.Sdk.InstallId; box.Sdk.Track("old"); box.Sdk.Barrier(); box.Sdk.Dispose();
        File.WriteAllText(System.IO.Path.Combine(box.Path,"state.json"),"{}");
        using var resumed = new Engine(box.Path,"http://127.0.0.1:1/v1/e",Pin); resumed.Initialize(Key);
        Check(resumed.InstallId != id,"corrupt id retained"); Check(!Events(resumed).Any(e=>e.GetProperty("n").GetString()=="old"),"old queue reassigned");
    }),
    ("unwritable path, unsupported host and competing writer stay inactive", () => {
        var path=System.IO.Path.Combine(System.IO.Path.GetTempPath(),Guid.NewGuid().ToString()); File.WriteAllText(path,"occupied");
        try { using var sdk=new Engine(path,"http://127.0.0.1:1",Pin); sdk.Initialize(Key); Check(sdk.InstallId=="","unwritable active"); sdk.Track("x"); } finally { File.Delete(path); }
        using var unsupported=new Box(platform:"android"); unsupported.Sdk.Initialize(Key); Check(unsupported.Sdk.InstallId=="","unsupported active"); Check(!Directory.Exists(unsupported.Path),"unsupported stored state");
        using var first = new Box(pin:Pin); first.Sdk.Initialize(Key); var id=first.Sdk.InstallId;
        using var second = new Engine(first.Path,"http://127.0.0.1:1",Pin); second.Initialize(Key); Check(second.InstallId=="","competing writer active");
        Check(first.Sdk.InstallId==id,"competing writer changed identity");
    }),
    ("POSIX directory and file modes are 0700/0600, reasserted on an existing directory", () => {
        if (OperatingSystem.IsWindows()) return;
        using var box = new Box(pin: Pin); box.Sdk.Initialize(Key); box.Sdk.Track("x"); box.Sdk.Advance(3000);
        var mask = UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute;
        Check(File.GetUnixFileMode(box.Path) == (UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute), "state dir not 0700");
        foreach (var file in Directory.EnumerateFiles(box.Path))
            Check((File.GetUnixFileMode(file) & mask) == 0, "file has group/other bits: " + file);
        box.Sdk.Dispose();
        // Loosen an existing directory and file, then confirm Open() re-asserts the mode
        // rather than trusting whatever an earlier, looser SDK version left behind.
        File.SetUnixFileMode(box.Path, UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupRead|UnixFileMode.OtherRead);
        var statePath = System.IO.Path.Combine(box.Path, "state.json");
        File.SetUnixFileMode(statePath, UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
        using var resumed = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin); resumed.Initialize(Key); _ = resumed.InstallId;
        Check(File.GetUnixFileMode(box.Path) == (UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute), "reused dir mode not reasserted");
        Check((File.GetUnixFileMode(statePath) & mask) == 0, "reused state.json mode not reasserted");
    }),
    ("a planted temp-path symlink is unlinked rather than followed", () => {
        if (OperatingSystem.IsWindows()) return;
        using var box = new Box(pin: Pin); box.Sdk.Initialize(Key); box.Sdk.Track("seed"); box.Sdk.Dispose();
        var victim = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jelto-symlink-victim-" + Guid.NewGuid());
        File.WriteAllText(victim, "precious");
        try
        {
            var tmp = System.IO.Path.Combine(box.Path, "state.json.tmp");
            File.CreateSymbolicLink(tmp, victim);
            using var resumed = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin); resumed.Initialize(Key);
            resumed.Track("after-resume"); resumed.Barrier();
            Check(File.ReadAllText(victim) == "precious", "planted symlink victim was overwritten");
            // Atomic() renames the temp file onto state.json on success, so the temp path
            // itself is gone; what matters is that it is never left as (or backed by) the
            // planted symlink.
            Check(!File.Exists(tmp) && (!File.Exists(System.IO.Path.Combine(box.Path, "state.json")) || (File.GetAttributes(System.IO.Path.Combine(box.Path, "state.json")) & FileAttributes.ReparsePoint) == 0), "temp path is still a symlink after an atomic write");
        }
        finally { File.Delete(victim); }
    }),
    ("a durable poisoned `t` cannot wedge the worker; wire values stay canonical", () => {
        using var box = new Box(pin: Pin); box.Sdk.Initialize(Key); box.Sdk.Track("poison"); box.Sdk.Barrier(); box.Sdk.Dispose();
        var queuePath = System.IO.Path.Combine(box.Path, "queue.jsonl");
        var lines = File.ReadAllLines(queuePath);
        for (var i = 0; i < lines.Length; i++)
            if (lines[i].Contains("\"n\":\"poison\"")) lines[i] = lines[i].Replace("\"t\":\"" + Pin + "\"", "\"t\":\"0" + Pin + "\"");
        File.WriteAllLines(queuePath, lines);
        using var server = new Server();
        using var resumed = new Engine(box.Path, server.Url, Pin); resumed.Initialize(Key); resumed.Advance(6000);
        Check(server.Requests.Any(), "no request arrived after a durable poisoned t");
        Check(server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).All(e => e.GetProperty("t").GetRawText() == Pin), "a poisoned t leaked onto the wire");
    }),
    ("batch limits and retries retain IDs and timestamps", () => {
        using var server=new Server { Status=503, RetryAfter="3" }; using var box=new Box(server.Url,Pin); box.Sdk.Initialize(Key); box.Sdk.Track("x"); box.Sdk.Advance(6000);
        var first=server.Bodies.First(); var state=State(box.Sdk); Check(state.GetProperty("backoff_step_ms").GetInt32()==2000,"backoff did not advance");
        box.Sdk.Advance(3000); Check(server.Bodies.Count==1,"Retry-After floor"); box.Sdk.Advance(1); Check(server.Bodies.Last()==first,"retry altered batch");
        server.Status=202; box.Sdk.Advance(5000); Check(Events(box.Sdk).Length==0,"accepted batch retained");
        var props=Enumerable.Range(0,20).ToDictionary(i=>"k"+i,i=>(object?)new string('z',200));
        for(var i=0;i<250;i++)box.Sdk.Track("large",props); box.Sdk.Advance(6000);
        Check(server.Bodies.All(b=>Encoding.UTF8.GetByteCount(b)<=65536),"body cap");
        Check(server.Requests.All(r=>r.GetProperty("e").GetArrayLength()<=100),"batch count cap");
    }),
    ("final responses, redirects and cookies", () => {
        using var server=new Server{Status=302,Redirect="http://127.0.0.1:1/leak"}; using var box=new Box(server.Url,Pin); box.Sdk.Initialize(Key); box.Sdk.Track("x"); box.Sdk.Advance(6000);
        Check(Events(box.Sdk).Length==0,"redirect was retried"); Check(server.Bodies.Count==1,"redirect followed");
        foreach(var status in new[]{400,402,500,202}) {
            server.Status=status; server.Body="malformed"; box.Sdk.Track("status"+status); box.Sdk.Advance(6000);
            Check(Events(box.Sdk).Length==0,"final status retained");
        }
        server.Body=new string('x',200000); box.Sdk.Track("oversized"); box.Sdk.Advance(6000); Check(Events(box.Sdk).Length==0,"oversized 202 retained");
        Check(server.Cookies.All(string.IsNullOrEmpty),"automatic cookies enabled");
    }),
    ("final install refusal is not re-enqueued in a loop", () => {
        using var server = new Server { Status = 400 };
        using var box = new Box(server.Url, Pin);
        box.Sdk.Initialize(Key); box.Sdk.Advance(25200000);
        box.Sdk.Advance(6000);
        Check(server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Count(e => e.GetProperty("n").GetString() == "install") == 1, "final install was retried");
        Check(!State(box.Sdk).GetProperty("install_claimed").GetBoolean(), "400 claimed an install");
    }),
    ("stop probe persists and drains alone after a restart", () => {
        using var server=new Server{Body="{\"stop\":{\"until\":1788134460,\"scope\":\"app\"}}"};
        using var box=new Box(server.Url,Pin); box.Sdk.Initialize(Key); box.Sdk.Track("x"); box.Sdk.Advance(6000); box.Sdk.Track("backlog"); box.Sdk.Advance(30000);
        Check(server.Bodies.Count==1,"sent during stop"); box.Sdk.Dispose();
        server.Body="{}"; using var resumed=new Engine(box.Path,server.Url,"1788134436000"); resumed.Initialize(Key); _=resumed.InstallId;
        resumed.Advance(24001);
        Check(server.Requests.ElementAt(1).GetProperty("e").GetArrayLength()==1,"probe mixed with queue");
        Check(server.Requests.ElementAt(1).GetProperty("e")[0].GetProperty("n").GetString()=="heartbeat","not heartbeat probe");
        Check(server.Requests.Last().GetProperty("e")[0].GetProperty("n").GetString()=="backlog","backlog not drained");
    }),
    ("stop.until is bounded to 30 days from receipt (wire §8, rev 0.26)", () => {
        using var server=new Server{Body="{\"stop\":{\"until\":4000000000,\"scope\":\"app\"}}"};
        using var far=new Box(server.Url,Pin); far.Sdk.Initialize(Key); far.Sdk.Track("x"); far.Sdk.Advance(6000);
        var receipt=BigInteger.Parse(Pin, CultureInfo.InvariantCulture)+6000;
        Check(State(far.Sdk).GetProperty("stop_until").GetString()==Wire.Decimal(receipt+2592000000),"until not bounded to 30 days from receipt");
        server.Body="{\"stop\":{\"until\":1788134460,\"scope\":\"app\"}}";
        using var near=new Box(server.Url,Pin); near.Sdk.Initialize(Key); near.Sdk.Track("x"); near.Sdk.Advance(6000);
        Check(State(near.Sdk).GetProperty("stop_until").GetString()=="1788134460000","near until altered");
    }),
    ("disable cancels active request; stale response cannot recreate files", () => {
        using var server=new Server{DelayMs=2000,Body="{\"stop\":{\"until\":2000000000,\"scope\":\"app\"}}"};
        using var box=new Box(server.Url); box.Sdk.Initialize(Key); box.Sdk.SetProps(new Dictionary<string,string>{{"license","paid"}});
        Wait(()=>server.Bodies.Count==1,3000); var watch=Stopwatch.StartNew(); box.Sdk.Disable();
        Check(watch.ElapsedMilliseconds<500,"disable waited for network"); Check(box.Sdk.InstallId=="","disable id");
        box.Sdk.Track("ignored"); Thread.Sleep(2200); Check(!Directory.EnumerateFileSystemEntries(box.Path).Any(),"stale response rewrote state");
        server.DelayMs=0;server.Body="{}";box.Sdk.Initialize(Key); Check(box.Sdk.InstallId!="","cannot reinitialize");
        Check(!State(box.Sdk).GetProperty("install_props").EnumerateObject().Any(),"disabled props returned");
    }),
    ("five-second timeout and bounded termination", () => {
        using var server=new Server{DelayMs=10000}; using var box=new Box(server.Url); box.Sdk.Initialize(Key); box.Sdk.SetProps(new Dictionary<string,string>{{"license","paid"}});
        Wait(()=>server.Bodies.Count==1,3000); var watch=Stopwatch.StartNew();
        Wait(()=>State(box.Sdk).GetProperty("backoff_step_ms").GetInt32()>0,6500);
        Check(watch.ElapsedMilliseconds is >=4500 and <6000,"request timeout");
        watch.Restart();box.Sdk.Terminate();Check(watch.ElapsedMilliseconds<650,"termination budget");
    }),
    ("Initialize starts its own worker thread directly, unblocked by a saturated ThreadPool", () => {
        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        ThreadPool.SetMinThreads(1, 1);
        var release = new ManualResetEventSlim(false);
        var saturate = Math.Max(Environment.ProcessorCount * 2, 4);
        for (var i = 0; i < saturate; i++) ThreadPool.QueueUserWorkItem(_ => release.Wait());
        try
        {
            using var box = new Box(pin: Pin); var watch = Stopwatch.StartNew();
            box.Sdk.Initialize(Key); var id = box.Sdk.InstallId;
            Check(watch.ElapsedMilliseconds < 500, "InstallId blocked behind a saturated ThreadPool: " + watch.ElapsedMilliseconds + " ms");
            Check(Guid.Parse(id).Version() == 4, "UUIDv4 missing under a saturated ThreadPool");
        }
        finally { release.Set(); ThreadPool.SetMinThreads(minWorker, minIo); }
    }),
    ("idle termination does not sleep its whole shutdown budget", () => {
        using var server = new Server(); using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key); box.Sdk.Advance(6000);
        Check(Events(box.Sdk).Length == 0, "queue not drained before termination");
        var watch = Stopwatch.StartNew(); box.Sdk.Terminate();
        Check(watch.ElapsedMilliseconds < 200, "idle termination exceeded 200 ms: " + watch.ElapsedMilliseconds);
    }),
    ("termination waits for acknowledged queue removal before allowing relaunch", () => {
        using var server = new Server();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var armed = false;
        using var box = new Box(server.Url, Pin, beforeStorageReplace: path => {
            if (Volatile.Read(ref armed) && System.IO.Path.GetFileName(path) == "queue.jsonl" && new FileInfo(path + ".tmp").Length == 0) {
                entered.Set(); release.Wait();
            }
        });
        box.Sdk.Initialize(Key); box.Sdk.Advance(0);
        var id = box.Sdk.InstallId;
        Volatile.Write(ref armed, true);
        var terminated = Task.Run(box.Sdk.Terminate);
        try {
            Check(entered.Wait(5000), "acknowledged queue compaction never started");
            Check(!terminated.Wait(100), "termination mistook an unfinished durable write for idle");
        }
        finally { release.Set(); Check(terminated.Wait(2000), "termination did not finish after compaction"); }
        using (var disk = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(box.Path, "state.json"))))
            Check(disk.RootElement.GetProperty("InstallClaimed").GetBoolean(), "acknowledgement not durable");
        Check(File.ReadAllText(System.IO.Path.Combine(box.Path, "queue.jsonl")) == "", "acknowledged batch remained on disk");
        using var resumed = new Engine(box.Path, server.Url, "1788159600000");
        resumed.Initialize(Key); Check(resumed.InstallId == id, "relaunch changed identity"); resumed.Advance(3000);
        Check(server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Count(e => e.GetProperty("n").GetString() == "install") == 1, "graceful restart resent an acknowledged install");
    }),
    ("bounded termination keeps the writer lease until its blocked worker finishes", () => {
        using var server = new Server();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var armed = false;
        using var box = new Box(server.Url, Pin, beforeStorageReplace: path => {
            if (Volatile.Read(ref armed) && System.IO.Path.GetFileName(path) == "queue.jsonl" && new FileInfo(path + ".tmp").Length == 0) {
                entered.Set(); release.Wait();
            }
        });
        box.Sdk.Initialize(Key); box.Sdk.Advance(0); Volatile.Write(ref armed, true);
        var terminated = Task.Run(() => { var watch = Stopwatch.StartNew(); box.Sdk.Terminate(); return watch.ElapsedMilliseconds; });
        try {
            Check(entered.Wait(5000), "queue compaction never started");
            Check(terminated.Wait(1000), "blocked filesystem made termination unbounded");
            Check(terminated.Result < 650, "termination exceeded its budget");
            using var contender = new Storage(box.Path, _ => {});
            Check(!contender.Open(), "termination released the writer lease while its worker still owned a write");
        }
        finally { release.Set(); Check(terminated.Wait(2000), "termination did not return"); }
        Wait(() => { using var contender = new Storage(box.Path, _ => {}); return contender.Open(); }, 2000);
    }),
    ("app updates baseline legacy state, compare exact versions and suppress same-day heartbeats", () => {
        using var box = new Box(pin: Pin, appVersion: "Release A+1"); box.Sdk.Initialize(Key);
        var id = box.Sdk.InstallId;
        Check(State(box.Sdk).GetProperty("last_app_version").GetString() == "Release A+1", "first baseline");
        Check(!Events(box.Sdk).Any(e => e.GetProperty("n").GetString() == "app_updated"), "first launch update");
        box.Sdk.Advance(0);
        var originalInstall = Events(box.Sdk).Single(e => e.GetProperty("n").GetString() == "install").GetProperty("id").GetString();
        box.Sdk.LegacyVersion(); box.Sdk.Dispose();
        using (var migrated = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "Release B+2")) {
            migrated.Initialize(Key); Check(migrated.InstallId == id, "legacy identity changed");
            Check(!Events(migrated).Any(e => e.GetProperty("n").GetString() == "app_updated"), "legacy initialization emitted update");
        }
        foreach (var current in new[]{"Release A+1", "Release A+1", "Release B+2", "Release A+1"}) {
            using var launch = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: current); launch.Initialize(Key);
            Check(launch.InstallId == id, "update identity changed"); launch.Initialize(Key);
        }
        using var inspect = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "Release A+1"); inspect.Initialize(Key);
        var queue = Events(inspect);
        Check(queue.Count(e => e.GetProperty("n").GetString() == "app_updated") == 3, "missed or repeated opaque transition");
        Check(queue.Count(e => e.GetProperty("n").GetString() == "heartbeat") == 1, "same-day heartbeat gate changed");
        Check(queue.Single(e => e.GetProperty("n").GetString() == "install").GetProperty("id").GetString() == originalInstall, "update replaced the original queued install");
        inspect.Reset(); Check(!Events(inspect).Any(e => e.GetProperty("n").GetString() == "app_updated"), "reset retained transitions");
        Check(State(inspect).GetProperty("last_app_version").GetString() == "Release A+1", "reset lost baseline");
        inspect.Disable(); inspect.Initialize(Key); Check(!Events(inspect).Any(e => e.GetProperty("n").GetString() == "app_updated"), "disable reinit emitted update");
    }),
    ("app versions preserve Unicode scalars and reject malformed UTF-16", () => {
        foreach (var invalid in new[]{"\uD800", "\uDC00", "A\uD800B", string.Concat(Enumerable.Repeat("😀",33))})
            Check(Wire.KnownAppVersion(invalid) is null, "invalid scalar version became known");
        foreach (var valid in new[]{" Release+α ", string.Concat(Enumerable.Repeat("😀",32)), "e\u0301", "é"})
            Check(Wire.KnownAppVersion(valid) == valid, "known version was normalized or truncated");
    }),
    ("unknown app versions preserve the last known baseline", () => {
        using var box = new Box(pin: Pin, appVersion: ""); box.Sdk.Initialize(Key); var id = box.Sdk.InstallId;
        Check(State(box.Sdk).GetProperty("last_app_version").ValueKind == JsonValueKind.Null, "missing version created baseline"); box.Sdk.Dispose();
        foreach (var current in new[]{"A", "", " \t", new string('x',33), "A", "B"}) {
            using var launch = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: current); launch.Initialize(Key); Check(launch.InstallId == id, "unknown version changed identity");
        }
        using var resumed = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "B"); resumed.Initialize(Key);
        Check(Events(resumed).Count(e => e.GetProperty("n").GetString() == "app_updated") == 1, "unknown versions emitted transitions");
        Check(State(resumed).GetProperty("last_app_version").GetString() == "B", "final baseline");
    }),
    ("offline retries preserve full transition metadata across later launches", () => {
        using var server = new Server { RetryAfter = "3" };
        using var box = new Box(server.Url, Pin, appVersion: "A"); box.Sdk.Initialize(Key); var id = box.Sdk.InstallId; box.Sdk.Dispose(); server.Status = 503;
        using (var update = new Engine(box.Path, server.Url, Pin, appVersion: "B")) { update.Initialize(Key, "desktop"); _ = update.InstallId; update.Advance(3000); }
        var before = server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).First(e => e.GetProperty("n").GetString() == "app_updated").GetRawText();
        using var later = new Engine(box.Path, server.Url, "1788134403000", appVersion: "C"); later.Initialize(Key, "different"); Check(later.InstallId == id, "offline identity changed");
        server.Status = 202; later.Advance(10000);
        var updates = server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Where(e => e.GetProperty("n").GetString() == "app_updated").ToArray();
        var oldId = JsonDocument.Parse(before).RootElement.GetProperty("id").GetString();
        Check(updates.Where(e => e.GetProperty("id").GetString() == oldId).All(e => e.GetRawText() == before), "retry rewrote transition metadata");
        Check(updates.Select(e => e.GetProperty("id").GetString()).Distinct().Count() == 2, "offline transition lost or duplicated");
        Check(updates.All(e => e.GetProperty("av").GetString() == e.GetProperty("props").GetProperty("to_version").GetString()), "version metadata mismatch");
        Check(Events(later).Length == 0, "accepted transitions retained");
    }),
    ("interrupted transition intent recovers idempotently before a later transition", () => {
        foreach (var queued in new[]{false,true}) {
            using var box = new Box(pin: Pin, appVersion: "A"); box.Sdk.Initialize(Key); var id = box.Sdk.InstallId; box.Sdk.Dispose();
            using (var storage = new Storage(box.Path, _ => {})) {
                Check(storage.Open(), "open recovery storage"); var queue = new EventBuffer(); var saved = storage.Load(queue);
                var props = Wire.Props("app_updated", new Dictionary<string,object?>{{"from_version","A"},{"to_version","B"}}, _ => {})!;
                var pending = EventRecord.Create("app_updated", Pin, props, metadata: new("B","macos","15","arm64","desktop","dotnet/0.1.0"));
                saved.LastAppVersion = "B"; saved.PendingUpdate = pending; Check(storage.Save(saved), "save intent");
                if (queued) { queue.Add(pending); Check(storage.Sync(queue.Snapshot(),true), "save queue before interrupted retirement"); }
            }
            using var resumed = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "C"); resumed.Initialize(Key); Check(resumed.InstallId == id, "recovery rotated");
            var updates = Events(resumed).Where(e => e.GetProperty("n").GetString() == "app_updated").ToArray();
            Check(updates.Length == 2 && updates.Select(e => e.GetProperty("id").GetString()).Distinct().Count() == 2, "intent lost or duplicated");
            using var state = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(box.Path,"state.json")));
            Check(state.RootElement.GetProperty("PendingUpdate").ValueKind == JsonValueKind.Null, "intent not retired before dispatch");
        }
    }),
    ("transition eviction cannot commit a discard while its intent remains live", () => {
        using var box = new Box(pin: Pin, appVersion: "A"); box.Sdk.Initialize(Key); _ = box.Sdk.InstallId; box.Sdk.Dispose();
        using var storage = new Storage(box.Path, _ => {}); Check(storage.Open(), "open eviction storage");
        var prior = new EventBuffer(); var saved = storage.Load(prior);
        var props = Wire.Props("app_updated", new Dictionary<string,object?>{{"from_version","A"},{"to_version","B"}}, _ => {})!;
        var pending = EventRecord.Create("app_updated", Pin, props, metadata: new("B","macos","15","arm64",null,"dotnet/0.1.0"));
        saved.LastAppVersion = "B"; saved.PendingUpdate = pending; Check(storage.Save(saved), "save pending transition");
        var admitted = new EventBuffer();
        for (var i = 0; i < EventBuffer.MaxEvents; i++) admitted.Add(EventRecord.Create("x" + i, Pin, "{}"u8.ToArray()));
        admitted.Add(pending, true); Check(!admitted.ContainsId(pending.Id), "oldest transition was not evicted");
        var before = File.ReadAllBytes(storage.QueuePath); var obstacle = storage.StatePath + ".tmp"; Directory.CreateDirectory(obstacle);
        Check(!storage.CommitUpdate(saved, admitted.Snapshot()), "failed retirement succeeded");
        Check(File.ReadAllBytes(storage.QueuePath).SequenceEqual(before), "discard committed while durable intent remained live");
        Directory.Delete(obstacle);
        Check(storage.CommitUpdate(saved, admitted.Snapshot()), "commit durable discard");
        var resumed = new EventBuffer(); var recovered = storage.Load(resumed);
        Check(recovered.PendingUpdate is null && !resumed.Contains("app_updated") && recovered.LastAppVersion == "B", "discarded transition resurrected");
    }),
    ("a persisted discard intent removes an older disk copy after queue-write failure", () => {
        using var box = new Box(pin: Pin, appVersion: "A"); box.Sdk.Initialize(Key); var id = box.Sdk.InstallId; box.Sdk.Dispose();
        var obstacle = System.IO.Path.Combine(box.Path, "queue.jsonl.tmp");
        using (var storage = new Storage(box.Path, _ => {})) {
            Check(storage.Open(), "open discard storage"); var queue = new EventBuffer(); var saved = storage.Load(queue);
            var props = Wire.Props("app_updated", new Dictionary<string,object?>{{"from_version","A"},{"to_version","B"}}, _ => {})!;
            var pending = EventRecord.Create("app_updated", Pin, props, metadata: new("B","macos","15","arm64",null,"dotnet/0.1.0"));
            saved.LastAppVersion = "B"; saved.PendingUpdate = pending; Check(storage.Save(saved), "save recovered intent");
            queue.Add(pending); Check(storage.Sync(queue.Snapshot(), true), "persist original queue copy");
            queue.Remove([pending.Id]); Directory.CreateDirectory(obstacle);
            Check(!storage.CommitUpdate(saved, queue.Snapshot()), "blocked discard queue write succeeded");
            Check(saved.PendingUpdateDiscarded, "discard decision was not durable");
        }
        Directory.Delete(obstacle);
        using var resumed = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "B"); resumed.Initialize(Key); Check(resumed.InstallId == id, "discard recovery rotated identity");
        Check(!Events(resumed).Any(e => e.GetProperty("n").GetString() == "app_updated"), "older disk copy resurrected after durable discard");
    }),
    ("discarded disk records consume no recovery queue capacity", () => {
        using var box = new Box(pin: Pin, appVersion: "A"); box.Sdk.Initialize(Key); _ = box.Sdk.InstallId; box.Sdk.Dispose();
        using var storage = new Storage(box.Path, _ => {}); Check(storage.Open(), "open capped recovery storage");
        var prior = new EventBuffer(); var saved = storage.Load(prior);
        var props = Wire.Props("app_updated", new Dictionary<string,object?>{{"from_version","A"},{"to_version","B"}}, _ => {})!;
        var discarded = EventRecord.Create("app_updated", Pin, props, metadata: new("B","macos","15","arm64",null,"dotnet/0.1.0"));
        saved.LastAppVersion = "B"; saved.PendingUpdate = discarded; saved.PendingUpdateDiscarded = true; Check(storage.Save(saved), "save discard marker");
        var oldDisk = new EventBuffer();
        for (var i = 0; i < EventBuffer.MaxEvents - 1; i++) oldDisk.Add(EventRecord.Create("kept" + i, Pin, "{}"u8.ToArray()));
        oldDisk.Add(discarded); Check(storage.Sync(oldDisk.Snapshot(), true), "seed older disk copy");
        var admitted = new EventBuffer(); admitted.Add(EventRecord.Create("startup", Pin, "{}"u8.ToArray()));
        _ = storage.Load(admitted);
        Check(admitted.Size.Count == EventBuffer.MaxEvents && admitted.Contains("kept0") && admitted.Contains("startup") && !admitted.ContainsId(discarded.Id), "discarded disk record evicted a retained event");
    }),
    ("startup admissions cannot resurrect a pending update evicted during journal replay", () => {
        using var box = new Box(pin: Pin, appVersion: "A"); box.Sdk.Initialize(Key); var id = box.Sdk.InstallId; box.Sdk.Dispose();
        using (var storage = new Storage(box.Path, _ => {})) {
            Check(storage.Open(), "open interrupted retirement storage");
            var saved = storage.Load(new EventBuffer());
            saved.InstallClaimed = true; // isolate update eviction from first-install queue admission
            var props = Wire.Props("app_updated", new Dictionary<string,object?>{{"from_version","A"},{"to_version","B"}}, _ => {})!;
            var update = EventRecord.Create("app_updated", Pin, props, metadata: new("B","macos","15","arm64",null,"dotnet/0.1.0"));
            saved.LastAppVersion = "B"; saved.PendingUpdate = update; Check(storage.Save(saved), "persist pending intent");
            var queue = new EventBuffer(); queue.Add(update);
            for (var i = 0; i < EventBuffer.MaxEvents - 1; i++) queue.Add(EventRecord.Create("kept" + i, Pin, "{}"u8.ToArray()));
            Check(storage.Sync(queue.Snapshot(), true), "persist queue before interrupted retirement");
        }
        using var resumed = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "B");
        lock (AdmissionGate(resumed)) { resumed.Initialize(Key); resumed.Track("startup"); }
        Check(resumed.InstallId == id, "recovery changed identity");
        var events = Events(resumed);
        Check(events.Length == EventBuffer.MaxEvents && !events.Any(e => e.GetProperty("n").GetString() == "app_updated"), "cap-evicted update was restored from its intent");
        Check(events.Any(e => e.GetProperty("n").GetString() == "kept0") && events.Any(e => e.GetProperty("n").GetString() == "startup"), "recovery evicted a newer retained event");
        using var durable = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(box.Path, "state.json")));
        Check(durable.RootElement.GetProperty("PendingUpdate").ValueKind == JsonValueKind.Null, "discarded intent was not retired");
    }),
    ("reset cannot reassign an old transition after an interrupted checkpoint", () => {
        foreach (var blocked in new[]{"state.json.tmp", "queue.jsonl.tmp"}) {
            using var box = new Box(pin: Pin, appVersion: "A"); box.Sdk.Initialize(Key); var oldId = box.Sdk.InstallId; box.Sdk.Dispose();
            var obstacle = System.IO.Path.Combine(box.Path, blocked);
            using (var update = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "B")) {
                update.Initialize(Key); Check(update.InstallId == oldId, "transition changed identity");
                Check(Events(update).Any(e => e.GetProperty("n").GetString() == "app_updated"), "missing reset input transition");
                Directory.CreateDirectory(obstacle); update.Reset(); Check(update.InstallId == "", "failed reset remained active");
            }
            Directory.Delete(obstacle);
            using var resumed = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "B"); resumed.Initialize(Key);
            Check(resumed.InstallId == oldId, "new identity committed before the old queue was cleared");
            if (blocked == "state.json.tmp") Check(!Events(resumed).Any(e => e.GetProperty("n").GetString() == "app_updated"), "reset clear was undone after state-write interruption");
        }
    }),
    ("failed transition writes preserve a recoverable baseline and never dispatch", () => {
        foreach (var blocked in new[]{"state.json.tmp","queue.jsonl.tmp"}) {
            using var box = new Box(pin: Pin, appVersion: "A"); box.Sdk.Initialize(Key); var id = box.Sdk.InstallId; box.Sdk.Dispose();
            var obstacle = System.IO.Path.Combine(box.Path,blocked); Directory.CreateDirectory(obstacle);
            using (var failed = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "B")) { failed.Initialize(Key); Check(failed.InstallId == "", "failed transition remained dispatchable"); }
            Directory.Delete(obstacle);
            using var recovered = new Engine(box.Path, "http://127.0.0.1:1/v1/e", Pin, appVersion: "B"); recovered.Initialize(Key); Check(recovered.InstallId == id, "write failure changed identity");
            Check(Events(recovered).Count(e => e.GetProperty("n").GetString() == "app_updated") == 1, "write failure lost or duplicated transition");
            Check(State(recovered).GetProperty("last_app_version").GetString() == "B", "write failure baseline mismatch");
        }
    }),
    ("a new local day inside one UTC day sends a heartbeat (C3c)", () => {
        using var zone = new Zone("America/Los_Angeles"); using var box = new Box(pin: MondayEveningLA); box.Sdk.Initialize(Key);
        CheckDays(box.Sdk, "20760", "20759"); box.Sdk.Dispose();
        using (var tuesday = new Engine(box.Path, Closed, TuesdayMorningLA)) {
            tuesday.Initialize(Key); CheckDays(tuesday, "20760", "20760");
            Check(Heartbeats(tuesday).SequenceEqual([MondayEveningLA, TuesdayMorningLA]), "Tuesday's heartbeat missing or misdated");
        }
        using var later = new Engine(box.Path, Closed, "1793732400000"); later.Initialize(Key);
        Check(Heartbeats(later).Length == 2, "a second heartbeat for the same day in both calendars");
    }),
    ("a running engine follows the local and the UTC midnight (C3c)", () => {
        using var zone = new Zone("America/Los_Angeles"); using var box = new Box(pin: MondayEveningLA); box.Sdk.Initialize(Key);
        box.Sdk.Advance(21599999); Check(Heartbeats(box.Sdk).Length == 1, "early heartbeat");
        box.Sdk.Advance(1); Check(Heartbeats(box.Sdk).Last() == "1793692800000", "local midnight missed");
        box.Sdk.Advance(57599999); Check(Heartbeats(box.Sdk).Length == 2, "repeated local day");
        box.Sdk.Advance(1); Check(Heartbeats(box.Sdk).Last() == "1793750400000", "UTC midnight missed");
        CheckDays(box.Sdk, "20761", "20760");
        box.Sdk.Reset(); CheckDays(box.Sdk, "20761", "20760"); Check(Heartbeats(box.Sdk).Length == 1, "reset identity did not send one heartbeat");
    }),
    ("the local day uses the offset in force at the instant", () => {
        using var zone = new Zone("America/Los_Angeles"); using var box = new Box(pin: "1793521800000"); box.Sdk.Initialize(Key);
        box.Sdk.Advance(55800000); Check(Heartbeats(box.Sdk).Length == 2, "UTC midnight missed");
        box.Sdk.Advance(27000000); Check(Heartbeats(box.Sdk).Length == 2, "summer offset kept after the clocks went back");
        box.Sdk.Advance(1800000); Check(Heartbeats(box.Sdk).Length == 3, "local midnight in standard time missed");
    }),
    ("state without a local day sends nothing extra and is filled in", () => {
        using var zone = new Zone("America/Los_Angeles"); using var box = new Box(pin: MondayEveningLA); Seed(box.Path, "1.0.0", lastDay: "20760");
        box.Sdk.Initialize(Key); CheckDays(box.Sdk, "20760", "20759"); Check(Heartbeats(box.Sdk).Length == 0, "an SDK update alone sent a heartbeat"); box.Sdk.Dispose();
        using var tuesday = new Engine(box.Path, Closed, TuesdayMorningLA); tuesday.Initialize(Key);
        Check(Heartbeats(tuesday).Length == 1, "the filled-in day was not kept");
    }),
    ("a running engine notices a changed time zone without touching the host's zone cache", () => {
        using var zone = new Zone("America/Los_Angeles"); using var box = new Box(pin: MondayEveningLA); box.Sdk.Initialize(Key); _ = box.Sdk.InstallId;
        var hostZone = TimeZoneInfo.Local;
        Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo"); box.Sdk.Advance(0);
        Check(Heartbeats(box.Sdk).Length == 2, "changed zone unnoticed"); CheckDays(box.Sdk, "20760", "20760");
        box.Sdk.Advance(0); Check(Heartbeats(box.Sdk).Length == 2, "changed zone sent twice");
        Check(ReferenceEquals(hostZone, TimeZoneInfo.Local), "the host's cached zone was replaced");
    }),
    ("device offset: system zone, empty and unknown TZ, instants outside the calendar", () => {
        var now = DateTimeOffset.UtcNow; var ms = new BigInteger(now.ToUnixTimeMilliseconds());
        using (new Zone(null)) { TimeZoneInfo.ClearCachedData(); Check(DeviceZone.OffsetMs(ms, false) == (long)TimeZoneInfo.Local.GetUtcOffset(now).TotalMilliseconds, "system zone offset"); }
        TimeZoneInfo.ClearCachedData();
        using (new Zone(":")) Check(DeviceZone.OffsetMs(ms, true) == 0, "empty TZ is UTC"); // .NET 8 cannot set a variable to ""
        using (new Zone("Asia/Tokyo")) {
            Check(DeviceZone.OffsetMs(ms, true) == 32400000, "named zone");
            foreach (var far in new[] { BigInteger.Parse("922337203685477580812345", CultureInfo.InvariantCulture), long.MaxValue, long.MinValue })
                Check(DeviceZone.OffsetMs(far, true) == 0, "an instant without a calendar date has an offset");
        }
    }),
    ("a stopped install stays unclaimed and the same event follows the probe (C4e)", () => {
        using var server = new Server { Body = Stopped(1788138000) }; using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key);
        box.Sdk.Advance(3000); box.Sdk.Advance(1800000);
        Check(server.Bodies.Count == 1, "sent during the stop"); Check(!State(box.Sdk).GetProperty("install_claimed").GetBoolean(), "a stopped install was claimed");
        Check(Events(box.Sdk).Single().GetProperty("n").GetString() == "install", "only the install is kept");
        server.Body = "{}"; box.Sdk.Advance(1800000);
        Check(Sent(server).SequenceEqual(["heartbeat,install", "heartbeat", "install"]), "probe and install order: " + string.Join('|', Sent(server)));
        Check(Installs(server).Distinct().Count() == 1, "the resent install changed"); Check(State(box.Sdk).GetProperty("install_claimed").GetBoolean(), "accepted install unclaimed");
    }),
    ("a stopped install survives a relaunch (C4e)", () => {
        using var server = new Server { Body = Stopped(1788138000) }; using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key); box.Sdk.Advance(3000); box.Sdk.Dispose();
        server.Body = "{}";
        foreach (var at in new[] { "1788141600000", "1788145200000" }) { using var next = new Engine(box.Path, server.Url, at); next.Initialize(Key); next.Advance(3000); Check(State(next).GetProperty("install_claimed").GetBoolean(), "claim"); }
        Check(Sent(server).SequenceEqual(["heartbeat,install", "heartbeat", "install"]), "relaunch order: " + string.Join('|', Sent(server)));
        Check(Installs(server).Distinct().Count() == 1, "the relaunch replaced the install");
    }),
    ("a stopped answer without a future stop never loops (C4e)", () => {
        using var server = new Server { Body = Stopped(null) }; using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key);
        box.Sdk.Advance(3000); box.Sdk.Advance(3600000); Check(server.Bodies.Count == 1, "the kept install caused a request");
        box.Sdk.Track("x"); box.Sdk.Advance(5000); box.Sdk.Advance(3600000); server.Body = "{}"; box.Sdk.Track("y"); box.Sdk.Advance(5000);
        Check(Sent(server).SequenceEqual(["heartbeat,install", "install,x", "install,y"]), "suspended account: " + string.Join('|', Sent(server)));
        foreach (var until in new[] { 1788134340L, 1788134403L }) {
            using var past = new Server { Body = Stopped(until) }; using var ahead = new Box(past.Url, Pin); ahead.Sdk.Initialize(Key);
            ahead.Sdk.Advance(3000); ahead.Sdk.Advance(3600000);
            Check(Sent(past).SequenceEqual(["heartbeat,install", "heartbeat"]), "past stop: " + string.Join('|', Sent(past)));
        }
    }),
    ("an install rejected for its content is still claimed (C4e)", () => {
        foreach (var body in new[] { "{\"rejected\":[{\"i\":1,\"reason\":\"invalid_field\"}]}", "{\"rejected\":[{\"i\":0,\"reason\":\"stopped\"}]}", "{\"rejected\":[{\"i\":1,\"reason\":\"not_yet_invented\"}]}" }) {
            using var server = new Server { Body = body }; using var box = new Box(server.Url, Pin); box.Sdk.Initialize(Key); box.Sdk.Advance(3000);
            Check(State(box.Sdk).GetProperty("install_claimed").GetBoolean() && Events(box.Sdk).Length == 0, "not settled by " + body);
        }
    }),
    ("adding, changing and removing the app slug keeps the install", () => {
        using var root = new Root(); string? id = null; string? install = null; var version = 1;
        foreach (var slug in new[] { null, "mac", "desktop", null }) {
            using var sdk = root.Launch(slug, version++ + ".0.0"); id ??= sdk.InstallId; Check(sdk.InstallId == id && id != "", "slug change rotated the identity");
            var queue = Events(sdk); install ??= queue.Single(e => e.GetProperty("n").GetString() == "install").GetProperty("id").GetString();
            Check(queue.Single(e => e.GetProperty("n").GetString() == "install").GetProperty("id").GetString() == install, "queue lost or install repeated");
            Check(queue.Count(e => e.GetProperty("n").GetString() == "app_updated") == version - 2, "version baseline lost");
            Check(File.Exists(System.IO.Path.Combine(root.Folder(slug), "state.json")), "state did not follow the slug");
        }
        Check(Directory.EnumerateFiles(root.Path, "state.json", SearchOption.AllDirectories).Count() == 1, "a second identity was left behind");
    }),
    ("two apps that share an assembly keep their own state", () => {
        using var root = new Root(); using var first = root.Launch("reader"); var one = first.InstallId;
        using var second = root.Launch("writer"); var two = second.InstallId; Check(two != "" && two != one, "adopted a running app");
        first.Dispose(); second.Dispose();
        using (var third = root.Launch("viewer")) Check(third.InstallId != "" && third.InstallId != one && third.InstallId != two, "adopted one of several");
        using (var again = root.Launch("reader")) { Check(again.InstallId == one, "first app changed"); again.Disable(); again.Initialize(Key, "reader"); Check(again.InstallId != one && again.InstallId != two, "opting in again kept or adopted an identity"); }
        using var writer = root.Launch("writer"); Check(writer.InstallId == two, "second app changed");
    }),
    ("opting in again never adopts another app's identity", () => {
        using var root = new Root(); string b;
        using (var a = root.Launch("reader")) { _ = a.InstallId; using var other = root.Launch("writer"); b = other.InstallId; a.Disable(); }
        using var back = root.Launch("reader"); Check(back.InstallId != "" && back.InstallId != b, "a disabled app adopted its sibling");
    }),
    ("a corrupt sibling is not adopted and another product key is out of reach", () => {
        using var root = new Root(); using (var a = root.Launch("reader")) _ = a.InstallId;
        using (var other = root.Launch("writer", key: "prd_conform002")) Check(other.InstallId != "", "other product");
        File.WriteAllText(System.IO.Path.Combine(root.Folder("reader"), "state.json"), "{}");
        using var c = root.Launch("viewer"); Check(c.InstallId != "" && Events(c).Count(e => e.GetProperty("n").GetString() == "install") == 1, "fresh install expected");
    }),
    ("a file held for a moment does not cost the identity or the queue", () => {
        foreach (var held in new[] { "queue.jsonl", "state.json" }) {
            using var root = new Root(); string id; using (var old = root.Launch(null)) { id = old.InstallId; old.Track("kept"); old.Barrier(); }
            var failures = 3;
            using (var moved = new Storage(root.Folder("mac"), _ => {}, path => { if (path.EndsWith(held, StringComparison.Ordinal) && failures-- > 0) throw new IOException("sharing violation"); }, true)) Check(moved.Open(), "gave up on " + held);
            using var sdk = root.Launch("mac"); Check(sdk.InstallId == id && Events(sdk).Any(e => e.GetProperty("n").GetString() == "kept"), "lost while " + held + " was held");
        }
    }),
    ("an interrupted move keeps the identity and the queue", () => {
        foreach (var blocked in new[] { "queue.jsonl", "state.json" }) {
            using var root = new Root(); string id; using (var old = root.Launch(null)) { id = old.InstallId; old.Track("kept"); old.Barrier(); }
            using (var crashed = new Storage(root.Folder("mac"), _ => {}, path => { if (path.EndsWith(blocked, StringComparison.Ordinal)) throw new IOException("crash"); }, true)) Check(!crashed.Open(), "started over instead of waiting for the old state");
            using var sdk = root.Launch("mac"); Check(sdk.InstallId == id, "identity lost when interrupted before " + blocked);
            Check(Events(sdk).Any(e => e.GetProperty("n").GetString() == "kept"), "queue lost when interrupted before " + blocked);
        }
    }),
    ("an updated app waits for the old version to exit before adopting", () => {
        using var root = new Root(); string id; using (var old = root.Launch(null)) id = old.InstallId;
        using var held = new Storage(root.Folder(null), _ => {}); Check(held.Open(), "hold the old folder");
        var release = Task.Run(() => { Thread.Sleep(200); held.Dispose(); });
        using var sdk = root.Launch("mac"); Check(sdk.InstallId == id, "a short overlap with the old version made a new install"); release.Wait();
    }),
    ("C11: 10,000 calls over 10 seconds, accounted memory and p99", () => {
        using var box=new Box(pin:Pin);box.Sdk.Initialize(Key);_=box.Sdk.InstallId;
        for(var i=0;i<100;i++)box.Sdk.Track("warmup");
        var times=new double[10000];var pace=Stopwatch.StartNew();
        for(var i=0;i<times.Length;i++) {
            var start=Stopwatch.GetTimestamp();box.Sdk.Track("budget");times[i]=Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if(i%10==9) { var wait=(i+1)-pace.ElapsedMilliseconds;if(wait>0)Thread.Sleep((int)wait); }
        }
        Array.Sort(times); var peak=State(box.Sdk).GetProperty("peak_accounted_state_bytes").GetInt32();
        Console.WriteLine($"C11: p99={times[9899]:F1} us, peak accounted={peak} B, duration={pace.ElapsedMilliseconds} ms");
        Check(times[9899]<=1000,"track p99 >1ms");Check(peak<=2097152,"SDK memory >2MiB");
    })
};
foreach (var test in tests)
{
    try { test.Run(); Console.WriteLine("PASS " + test.Name); }
    catch (Exception error) { failures++; Console.Error.WriteLine("FAIL " + test.Name + ": " + error); }
}
Console.WriteLine($"{tests.Length - failures} passed, {failures} failed; {System.Runtime.InteropServices.RuntimeInformation.OSDescription}; {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}; .NET {Environment.Version}");
return failures == 0 ? 0 : 1;

static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static object AdmissionGate(Engine sdk) => typeof(Engine).GetField("gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(sdk)!;
static JsonElement State(Engine sdk) { using var doc = JsonDocument.Parse(sdk.Export()); return doc.RootElement.Clone(); }
static JsonElement[] Events(Engine sdk) => State(sdk).GetProperty("queue").GetProperty("events").EnumerateArray().ToArray();
static string[] Heartbeats(Engine sdk) => Events(sdk).Where(e => e.GetProperty("n").GetString() == "heartbeat").Select(e => e.GetProperty("t").GetString()!).ToArray();
static void CheckDays(Engine sdk, string utc, string local)
{
    var state = State(sdk); var actual = (state.GetProperty("last_heartbeat_day").GetString(), state.GetProperty("last_heartbeat_local_day").GetString());
    Check(actual == (utc, local), "heartbeat days " + actual);
}
static void Seed(string path, string version, string lastDay)
{
    using var storage = new Storage(path, _ => { }); Check(storage.Open(), "open seed storage");
    Check(storage.Save(new State { InstallId = Guid.NewGuid().ToString("D"), InstallClaimed = true, LastAppVersion = version, LastHeartbeatDay = lastDay }), "seed state");
}
static string Stopped(long? until) => "{\"rejected\":[{\"i\":0,\"reason\":\"stopped\"},{\"i\":1,\"reason\":\"stopped\"}]" + (until is null ? "}" : ",\"stop\":{\"until\":" + until + ",\"scope\":\"app\"}}");
static string[] Sent(Server server) => server.Requests.Select(r => string.Join(',', r.GetProperty("e").EnumerateArray().Select(e => e.GetProperty("n").GetString()))).ToArray();
static string[] Installs(Server server) => server.Requests.SelectMany(r => r.GetProperty("e").EnumerateArray()).Where(e => e.GetProperty("n").GetString() == "install").Select(e => e.GetRawText()).ToArray();
static void Wait(Func<bool> predicate, int millis) { var until = Environment.TickCount64 + millis; while (!predicate()) { if (Environment.TickCount64 >= until) throw new TimeoutException(); Thread.Sleep(10); } }

internal static class Uuid { internal static int Version(this Guid id) => Convert.ToInt32(id.ToString("D")[14].ToString(), 16); }
internal sealed class Box : IDisposable
{
    internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jelto-dotnet-test-" + Guid.NewGuid());
    internal Engine Sdk { get; }
    internal Box(string? endpoint = null, string? pin = null, string? platform = null, string? appVersion = null, Action<string>? beforeStorageReplace = null) => Sdk = new(Path, endpoint ?? "http://127.0.0.1:1/v1/e", pin, platform, appVersion, beforeStorageReplace);
    public void Dispose() { Sdk.Dispose(); try { Directory.Delete(Path, true); } catch { } }
}
internal sealed class Zone : IDisposable
{
    private readonly string? before = Environment.GetEnvironmentVariable("TZ");
    internal Zone(string? name) => Environment.SetEnvironmentVariable("TZ", name);
    public void Dispose() => Environment.SetEnvironmentVariable("TZ", before);
}
internal sealed class Root : IDisposable
{
    internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jelto-dotnet-root-" + Guid.NewGuid());
    internal string Folder(string? slug) => Storage.DefaultDirectory("prd_conform001", slug, "macos", Path);
    internal Engine Launch(string? slug, string version = "1.0.0", string key = "prd_conform001")
    {
        var sdk = new Engine(null, "http://127.0.0.1:1/v1/e", "1788134400000", "macos", version, stateRoot: Path);
        sdk.Initialize(key, slug); return sdk;
    }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}
internal sealed class Server : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource cancelled = new();
    internal string Url { get; }
    internal ConcurrentQueue<string> Bodies { get; } = new();
    internal IEnumerable<JsonElement> Requests => Bodies.Select(b => { using var doc = JsonDocument.Parse(b); return doc.RootElement.Clone(); });
    internal ConcurrentQueue<string?> Cookies { get; } = new();
    internal int Status = 202, DelayMs;
    internal string Body = "{}";
    internal string? RetryAfter, Redirect;
    internal Server()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var prefix = $"http://127.0.0.1:{port}/"; Url = prefix + "v1/e"; listener.Prefixes.Add(prefix); listener.Start(); _ = Serve();
    }
    private async Task Serve()
    {
        while (!cancelled.IsCancellationRequested)
        {
            HttpListenerContext ctx; try { ctx = await listener.GetContextAsync(); } catch { return; }
            _ = Reply(ctx);
        }
    }
    private async Task Reply(HttpListenerContext ctx)
    {
        try
        {
            using var input = new StreamReader(ctx.Request.InputStream); Bodies.Enqueue(await input.ReadToEndAsync()); Cookies.Enqueue(ctx.Request.Headers["Cookie"]);
            var status = Status; var body = Body; var delay = DelayMs;
            if (delay > 0) await Task.Delay(delay, cancelled.Token);
            ctx.Response.StatusCode = status; ctx.Response.Headers["Set-Cookie"] = "tracking=no; Path=/";
            if (RetryAfter is not null) ctx.Response.Headers["Retry-After"] = RetryAfter;
            if (Redirect is not null) ctx.Response.Headers["Location"] = Redirect;
            var bytes = Encoding.UTF8.GetBytes(body); ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes); ctx.Response.Close();
        }
        catch { }
    }
    public void Dispose() { cancelled.Cancel(); listener.Close(); cancelled.Dispose(); }
}
