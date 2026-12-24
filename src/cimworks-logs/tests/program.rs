// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

//! Runs the program on made-up logs in a temporary folder. Doesn't need the game.

use std::fs::{self, File};
use std::io::{BufRead, BufReader, Write};
use std::path::PathBuf;
use std::process::{Child, Command, Output, Stdio};
use std::sync::mpsc::{self, Receiver};
use std::thread;
use std::time::Duration;

struct UserData(PathBuf);

impl UserData {
    fn new(name: &str) -> Self {
        let folder = format!("cimworks-logs-{}-{name}", std::process::id());
        let root = std::env::temp_dir().join(folder);
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(root.join("Logs")).unwrap();
        fs::create_dir_all(root.join("Mods/MyMod")).unwrap();
        fs::create_dir_all(root.join("Mods/Loader")).unwrap();
        fs::write(root.join("Mods/Loader/HotReload.Loader.dll"), "").unwrap();
        UserData(root)
    }

    fn write(&self, file: &str, text: &str) {
        fs::write(self.0.join(file), text.replace('\n', "\r\n")).unwrap();
    }

    fn add(&self, file: &str, text: &str) {
        let path = self.0.join(file);
        let mut file = File::options()
            .create(true)
            .append(true)
            .open(path)
            .unwrap();
        file.write_all(text.replace('\n', "\r\n").as_bytes())
            .unwrap();
    }

    fn command(&self, args: &[&str]) -> Command {
        let mut command = Command::new(env!("CARGO_BIN_EXE_cimworks-logs"));
        command.arg("--user-data").arg(&self.0).args(args);
        command
    }

    fn run(&self, args: &[&str]) -> Output {
        self.command(args).output().unwrap()
    }
}

impl Drop for UserData {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn text(bytes: &[u8]) -> String {
    String::from_utf8_lossy(bytes).replace("\r\n", "\n")
}

const MOD_LOG: &str = "\
[2026-12-13 23:59:58,100] [INFO]  MyMod loading
[2026-12-14 10:00:05,000] [WARN]  No save data
[2026-12-14 10:00:09,000] [INFO]  MyMod ready
";

const RELOADER_LOG: &str = "\
[2026-12-14 09:59:00,000] [INFO]  Watching C:\\hot for hot modules
[2026-12-14 10:00:07,000] [INFO]  Reloaded MyMod as MyMod.hot2 in 168 ms
[2026-12-14 10:00:08,000] [ERROR]  Hot reload of Other.dll as Other.hot2 failed
Exception: not ours
[2026-12-14 10:00:08,500] [WARN]  Duplicate mod check failed
";

const PLAYER_LOG: &str = "\
Mono path[0] = 'D:/Managed'
[MyMod.Mod] [WARN]  No save data
[MyMod.Mod] [ERROR]  already in the mod's own log

NullReferenceException: Object reference not set
  at MyMod.Wheels.OnUpdate () [0x00001] in Wheels.cs:12
0x00007ffb800fc90d (UnityPlayer) UnityMain
0x000002d8f6734f28 (Mono JIT Code) MyMod.Wheels:OnUpdate ()

NullReferenceException: Object reference not set
  at MyMod.Wheels.OnUpdate () [0x00001] in Wheels.cs:12
0x00007ffb800fc90d (UnityPlayer) UnityMain
0x000002d8f6734f28 (Mono JIT Code) MyMod.Wheels:OnUpdate ()

InvalidOperationException: someone else's
  at MyModTools.Horn.OnUpdate ()

";

#[test]
fn shows_what_concerns_the_mod_in_order() {
    let data = UserData::new("once");
    data.write("Logs/MyMod.Mod.log", MOD_LOG);
    data.write("Logs/HotReload.log", RELOADER_LOG);
    data.write(
        "Logs/MyModTools.log",
        "[2026-12-14 10:00:00,000] [INFO]  other mod\n",
    );
    data.write("Player.log", PLAYER_LOG);

    // Without a name, it's the only mod in Mods besides the reloader.
    let output = data.run(&["--once"]);
    assert_eq!(
        text(&output.stdout),
        "\
-- 2026-12-13
23:59:58 [MyMod.Mod] MyMod loading
-- 2026-12-14
10:00:05 [MyMod.Mod] WARN No save data
10:00:07 [HotReload] Reloaded MyMod as MyMod.hot2 in 168 ms
10:00:08 [HotReload] WARN Duplicate mod check failed
10:00:09 [MyMod.Mod] MyMod ready
-- Errors in Player.log, which doesn't say when
         [Player] NullReferenceException: Object reference not set
      at MyMod.Wheels.OnUpdate () [0x00001] in Wheels.cs:12
    0x000002d8f6734f28 (Mono JIT Code) MyMod.Wheels:OnUpdate ()
    (the same 1 more time)
"
    );
    assert!(output.status.success());

    let last = text(&data.run(&["mymod", "--once", "--lines", "1"]).stdout);
    assert!(last.contains("MyMod ready") && !last.contains("Reloaded MyMod"));
    assert!(last.contains("NullReferenceException") && last.contains("1 more time"));
    assert!(data.run(&["--once", "--lines", "0"]).stdout.is_empty());

    let all = text(&data.run(&["--once", "--all-errors"]).stdout);
    assert!(all.contains("someone else's") && all.contains("Exception: not ours"));
    assert!(!all.contains("already in the mod's own log"));

    fs::create_dir_all(data.0.join("Mods/OtherMod")).unwrap();
    data.write("Logs/OtherMod.log", MOD_LOG);
    data.add(
        "Logs/HotReload.log",
        "[2026-12-14 10:00:10,000] [ERROR]  OtherMod needs a game restart: Marker.More is new\n",
    );
    let shown = |name| text(&data.run(&[name, "--once"]).stdout).contains("Marker.More");
    assert!(!shown("MyMod") && shown("OtherMod"));
}

#[test]
fn a_chatty_log_does_not_hide_a_warning() {
    let data = UserData::new("chatty");
    let entry = |second: u32, level: &str, text: &str| {
        format!("[2026-12-14 10:00:{second:02},000] [{level}]  {text}\n")
    };
    let mut log = entry(1, "ERROR", "an old error") + "Exception: with its cause\n";
    // The same warning, with something else in between every time.
    for second in 2..5 {
        log += &entry(second, "WARN", "can't read this save");
        log += &entry(second, "INFO", "loading");
    }
    for second in 10..40 {
        log += &entry(second, "INFO", &format!("chatter {second}"));
    }
    data.write("Logs/MyMod.log", &log);

    let shown = |lines| text(&data.run(&["--once", "--lines", lines]).stdout);
    let two = "\
10:00:38 [MyMod] chatter 38
10:00:39 [MyMod] chatter 39
";
    assert_eq!(
        shown("2"),
        format!(
            "\
-- Earlier warnings and errors
-- 2026-12-14
10:00:01 [MyMod] ERROR an old error
    Exception: with its cause
10:00:02 [MyMod] WARN can't read this save
    (the same 2 more times)
-- Latest entries
{two}"
        )
    );
    let one = shown("1");
    assert!(one.starts_with("-- Earlier warnings and errors, without the oldest\n"));
    assert!(one.contains("can't read this save") && !one.contains("an old error"));
    // Nothing is left to add once the latest entries go back far enough.
    assert!(!shown("100").contains("-- Earlier"));
}

#[test]
fn says_what_is_wrong() {
    let data = UserData::new("wrong");
    let typo = data.run(&["MyMood", "--once"]);
    let message = text(&typo.stderr);
    assert_eq!(typo.status.code(), Some(1));
    assert!(message.contains("No log of MyMood yet") && message.contains("Local mods: MyMod"));

    fs::create_dir_all(data.0.join("Mods/Another")).unwrap();
    let several = data.run(&[]);
    assert_eq!(several.status.code(), Some(2));
    assert!(text(&several.stderr).contains("\n  Another\n  MyMod"));

    for bad in [&["--lines", "x"][..], &["--nope"], &["a", "b"], &[""]] {
        assert_eq!(data.run(bad).status.code(), Some(2), "{bad:?}");
    }
    assert!(data.run(&["--help"]).status.success());
    let no_folder = Command::new(env!("CARGO_BIN_EXE_cimworks-logs"))
        .args(["--user-data", "does-not-exist", "MyMod"])
        .output()
        .unwrap();
    assert_eq!(no_folder.status.code(), Some(1));
}

struct Following {
    child: Child,
    lines: Receiver<String>,
}

impl Following {
    fn start(mut command: Command) -> Self {
        let mut child = command.stdout(Stdio::piped()).spawn().unwrap();
        let out = BufReader::new(child.stdout.take().unwrap());
        let (send, lines) = mpsc::channel();
        thread::spawn(move || {
            out.lines()
                .map_while(Result::ok)
                .all(|l| send.send(l).is_ok())
        });
        Following { child, lines }
    }

    /// The lines up to the first one that contains this.
    fn until(&self, part: &str) -> Vec<String> {
        let mut seen = Vec::new();
        loop {
            match self.lines.recv_timeout(Duration::from_secs(10)) {
                Ok(line) => seen.push(line),
                Err(_) => panic!("never saw '{part}', only {seen:#?}"),
            }
            if seen.last().unwrap().contains(part) {
                return seen;
            }
        }
    }
}

impl Drop for Following {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

#[test]
fn follows_a_session_and_the_next_one() {
    let data = UserData::new("follow");
    data.write("Player.log", "Exception: half written\n");
    let following = Following::start(data.command(&["MyMod"]));
    let start = following.until("Press Ctrl+C").join("\n");
    assert!(start.contains("No log of MyMod yet") && !start.contains("half written"));
    data.add("Player.log", "  at MyMod.Wheels.OnCreate ()\n\n");
    let late = following.until("MyMod.Wheels.OnCreate");
    assert!(late[0].contains("Exception: half written"), "{late:#?}");

    // The mod's log appears while we're looking.
    data.add(
        "Logs/MyMod.log",
        "[2026-12-14 10:00:00,000] [INFO]  hello\n",
    );
    following.until("10:00:00 [MyMod] hello");

    // An error and its stack trace, written in two goes.
    data.add(
        "Player.log",
        "[SceneFlow] [CRITICAL]  System update error during GameSimulation->Wheels:\n",
    );
    thread::sleep(Duration::from_millis(600));
    data.add(
        "Player.log",
        "System.Exception: flat tire\n  at MyMod.Wheels.OnUpdate ()\n\n",
    );
    let error = following.until("at MyMod.Wheels.OnUpdate");
    assert_eq!(error.len(), 3, "{error:#?}");
    assert!(error[0].contains("[SceneFlow] CRITICAL System update error"));

    // The same error every frame is one entry and a count.
    let frame = "Exception: flat tire\n  at MyMod.Horn.OnUpdate ()\n\n";
    data.add("Player.log", &frame.repeat(500));
    data.add(
        "Player.log",
        "Exception: out of fuel\n  at MyMod.Horn.OnUpdate ()\n\n",
    );
    let repeats = following.until("out of fuel");
    assert_eq!(repeats.len(), 4, "{repeats:#?}");
    assert!(repeats[2].contains("the same 499 more times"));

    // The game is launched again: it starts its logs over.
    data.write("Player.log", "Mono path[0] = 'D:/Managed'\n");
    following.until("-- The game started");
    data.write(
        "Logs/MyMod.log",
        "[2026-12-15 09:00:00,000] [INFO]  hello again\n",
    );
    let again = following.until("09:00:00 [MyMod] hello again");
    assert!(again.contains(&"-- 2026-12-15".to_string()), "{again:#?}");
}
