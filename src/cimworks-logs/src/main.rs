// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

//! cimworks-logs: one live view of what concerns a mod in the game's logs: the mod's own logs, what the hot reloader says
//! about it, and its errors in Player.log. `cimworks logs` starts it. It only ever reads.

mod entry;
mod tail;

use std::collections::BTreeSet;
use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::thread;
use std::time::{Duration, Instant};

use entry::{is_native_frame, mentions, Entry, Splitter};
use tail::Tail;

const POLL: Duration = Duration::from_millis(200);
/// How often to say that the same entry keeps coming, as an error in a system does every frame.
const REPEAT_NOTE: Duration = Duration::from_secs(5);
const RELOADER_LOGS: [&str; 2] = ["HotReload", "HotReload.Loud"];
const RELOADER_DLL: &str = "HotReload.Loader.dll";

const USAGE: &str = "\
Usage: cimworks logs [mod] [options]

Shows what a mod logged, what the hot reloader says about it and its errors in Player.log, then
follows them until you press Ctrl+C. Without a name, it takes the one mod in your Mods folder.

  --lines <n>    how many of the latest entries to show first (default: 30), after up to as many
                 warnings and errors from before those
  --once         stop after those instead of following
  --all-errors   show every error in Player.log and from the hot reloader, not only those that
                 name the mod";

struct Options {
    user_data: PathBuf,
    name: Option<String>,
    lines: usize,
    once: bool,
    all_errors: bool,
}

/// What stops the program: a message and an exit code.
struct Stop(String, u8);

impl From<io::Error> for Stop {
    /// Only printing fails this way: whatever read our output is gone, so there's nobody left to tell.
    fn from(_: io::Error) -> Self {
        Stop(String::new(), 0)
    }
}

fn main() -> ExitCode {
    match run() {
        Ok(()) => ExitCode::SUCCESS,
        Err(Stop(message, code)) => {
            if !message.is_empty() {
                eprintln!("{message}");
            }
            ExitCode::from(code)
        }
    }
}

fn run() -> Result<(), Stop> {
    let options = parse_args(std::env::args().skip(1))?;
    if !options.user_data.is_dir() {
        let folder = options.user_data.display();
        return Err(Stop(
            format!("The game's user data folder {folder} doesn't exist."),
            1,
        ));
    }
    let name = match &options.name {
        Some(name) => name.clone(),
        None => only_mod(&options.user_data)?,
    };
    let mut view = View::new(&options, &name);
    view.find_logs();
    let found = view.logs.iter().any(|l| l.kind == Kind::Mod);
    if !found && options.once {
        return Err(Stop(view.no_log_yet(), 1));
    }

    view.show_earlier()?;
    if options.once {
        return Ok(());
    }
    writeln!(view.out)?;
    if !found {
        writeln!(view.out, "{}", view.no_log_yet())?;
    }
    writeln!(view.out, "Following {name}. Press Ctrl+C to stop.")?;
    loop {
        view.out.flush()?;
        thread::sleep(POLL);
        view.find_logs();
        view.show_new()?;
    }
}

fn parse_args(mut args: impl Iterator<Item = String>) -> Result<Options, Stop> {
    let usage = |problem: String| Stop(format!("{problem}\n\n{USAGE}"), 2);
    let mut user_data = None;
    let mut options = Options {
        user_data: PathBuf::new(),
        name: None,
        lines: 30,
        once: false,
        all_errors: false,
    };
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--user-data" => user_data = args.next(),
            "--lines" => {
                options.lines = args
                    .next()
                    .and_then(|n| n.parse().ok())
                    .ok_or_else(|| usage("--lines needs a number.".into()))?
            }
            "--once" => options.once = true,
            "--all-errors" => options.all_errors = true,
            "--help" | "-h" => {
                println!("{USAGE}");
                return Err(Stop(String::new(), 0));
            }
            _ if arg.starts_with('-') => return Err(usage(format!("Unknown option {arg}."))),
            _ if options.name.is_some() => {
                return Err(usage(format!("Don't know what to do with '{arg}'.")))
            }
            _ if arg.trim().is_empty() => return Err(usage("The mod's name is empty.".into())),
            _ => options.name = Some(arg),
        }
    }
    options.user_data = user_data
        .ok_or_else(|| usage("Start this with `cimworks logs`, or add --user-data <dir>.".into()))?
        .into();
    Ok(options)
}

/// The local mods: the folders in Mods, except the hot reloader's.
fn local_mods(user_data: &Path) -> Vec<String> {
    let mut names: Vec<String> = fs::read_dir(user_data.join("Mods"))
        .into_iter()
        .flatten()
        .flatten()
        .filter(|entry| entry.path().is_dir() && !entry.path().join(RELOADER_DLL).exists())
        .map(|entry| entry.file_name().to_string_lossy().into_owned())
        .collect();
    names.sort_by_key(|n| n.to_lowercase());
    names
}

fn only_mod(user_data: &Path) -> Result<String, Stop> {
    let mut names = local_mods(user_data);
    match names.len() {
        1 => Ok(names.remove(0)),
        0 => Err(Stop(
            "There are no local mods in your Mods folder. Name one: cimworks logs <mod>".into(),
            2,
        )),
        _ => Err(Stop(
            format!(
                "Several local mods. Name one: cimworks logs <mod>\n  {}",
                names.join("\n  ")
            ),
            2,
        )),
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Kind {
    Mod,
    Reloader,
    /// Player.log
    Game,
}

struct Log {
    /// The file's name without ".log".
    label: String,
    kind: Kind,
    tail: Tail,
    splitter: Splitter,
}

/// An entry that was there before we started: its time, the log's label and the entry.
type Earlier = (String, String, Entry);

struct View<'a> {
    options: &'a Options,
    name: &'a str,
    logs: Vec<Log>,
    out: io::StdoutLock<'static>,
    date: String,
    /// The last entry on screen, and how often it came again since the last word about that.
    last: Option<(String, Entry)>,
    repeats: usize,
    noted: Instant,
}

impl<'a> View<'a> {
    fn new(options: &'a Options, name: &'a str) -> Self {
        View {
            options,
            name,
            logs: Vec::new(),
            out: io::stdout().lock(),
            date: String::new(),
            last: None,
            repeats: 0,
            noted: Instant::now(),
        }
    }

    /// Adds the logs that concern the mod and weren't there before. Mods create theirs while the game starts.
    fn find_logs(&mut self) {
        let folder = self.options.user_data.join("Logs");
        let mut files: BTreeSet<PathBuf> = fs::read_dir(folder)
            .into_iter()
            .flatten()
            .flatten()
            .map(|entry| entry.path())
            .filter(|path| path.extension().is_some_and(|e| e == "log"))
            .collect();
        files.insert(self.options.user_data.join("Player.log"));
        for path in files {
            let label = path.file_stem().unwrap_or_default().to_string_lossy();
            let Some(kind) = self.kind_of(&label) else {
                continue;
            };
            if !path.exists() || self.logs.iter().any(|l| l.label == label) {
                continue;
            }
            self.logs.push(Log {
                label: label.into_owned(),
                kind,
                tail: Tail::new(path),
                splitter: Splitter::new(kind == Kind::Game),
            });
        }
    }

    /// Whose log it is, or None if it doesn't concern this mod. Also goes for the names in Player.log.
    fn kind_of(&self, label: &str) -> Option<Kind> {
        let (label, name) = (label.to_lowercase(), self.name.to_lowercase());
        if label == name
            || label
                .strip_prefix(&name)
                .is_some_and(|r| r.starts_with('.'))
        {
            Some(Kind::Mod)
        } else if RELOADER_LOGS.iter().any(|l| l.to_lowercase() == label) {
            Some(Kind::Reloader)
        } else {
            (label == "player").then_some(Kind::Game)
        }
    }

    fn concerns_mod(&self, kind: Kind, entry: &Entry) -> bool {
        match kind {
            Kind::Mod => true,
            Kind::Reloader => {
                // Trouble with the reloader itself concerns every mod.
                let trouble = entry.is_error() || entry.is_warning();
                entry.mentions(self.name)
                    || (trouble && !self.is_about_another_mod(&entry.lines[0]))
                    || (entry.is_error() && self.options.all_errors)
            }
            Kind::Game => {
                // Player.log repeats the errors in the logs we already follow.
                let repeated = entry
                    .logger
                    .as_deref()
                    .is_some_and(|l| matches!(self.kind_of(l), Some(Kind::Mod | Kind::Reloader)));
                !repeated && (self.options.all_errors || entry.mentions(self.name))
            }
        }
    }

    /// For a message of the hot reloader that doesn't name this mod. It names other mods, or the DLL of a module.
    fn is_about_another_mod(&self, message: &str) -> bool {
        message.contains(".dll")
            || local_mods(&self.options.user_data)
                .iter()
                .any(|name| mentions(message, name))
    }

    fn no_log_yet(&self) -> String {
        let name = self.name;
        let mut text = format!(
            "No log of {name} yet. cimworks looks for {name}.log and {name}.<anything>.log in {}.",
            self.options.user_data.join("Logs").display()
        );
        let mods = local_mods(&self.options.user_data);
        if !mods.is_empty() && !mods.iter().any(|m| m.eq_ignore_ascii_case(name)) {
            text += &format!("\nLocal mods: {}", mods.join(", "));
        }
        text
    }

    /// What's in the logs already, in the order it happened. Player.log doesn't say when, so its errors come last.
    fn show_earlier(&mut self) -> io::Result<()> {
        let mut timed: Vec<Earlier> = Vec::new();
        let mut errors: Vec<Earlier> = Vec::new();
        let mut logs = std::mem::take(&mut self.logs);
        for log in &mut logs {
            let mut entries: Vec<Entry> = Vec::new();
            let mut lines = log.tail.read().unwrap_or_default().lines;
            if self.options.once {
                lines.extend(log.tail.rest());
            }
            entries.extend(lines.iter().filter_map(|l| log.splitter.push(l)));
            if let Some(open) = &mut log.splitter.open {
                entries.push(open.clone());
                if self.concerns_mod(log.kind, open) {
                    open.shown = open.lines.len();
                }
            }
            let mut time = String::new();
            for entry in entries {
                if let Some(t) = &entry.time {
                    time.clone_from(t);
                }
                if self.concerns_mod(log.kind, &entry) {
                    let group = if log.kind == Kind::Game {
                        &mut errors
                    } else {
                        &mut timed
                    };
                    group.push((time.clone(), log.label.clone(), entry));
                }
            }
        }
        self.logs = logs;
        timed.sort_by(|a, b| a.0.cmp(&b.0));

        // A chatty log would push the one warning that matters out of the latest entries.
        let latest = timed.split_off(self.start_of_last(&timed));
        timed.retain(|(_, _, entry)| entry.is_error() || entry.is_warning());
        let trouble = timed.split_off(self.start_of_last(&timed));
        if !trouble.is_empty() {
            self.heading(if timed.is_empty() {
                "Earlier warnings and errors"
            } else {
                "Earlier warnings and errors, without the oldest"
            })?;
            self.show_all(trouble)?;
            self.heading("Latest entries")?;
        }
        self.show_all(latest)?;

        let errors = errors.split_off(self.start_of_last(&errors));
        if !errors.is_empty() {
            self.heading("Errors in Player.log, which doesn't say when")?;
            self.show_all(errors)?;
        }
        Ok(())
    }

    /// Where the last `--lines` of these entries start. One that came several times in a row counts once.
    fn start_of_last(&self, entries: &[Earlier]) -> usize {
        let mut left = self.options.lines;
        let mut start = entries.len();
        while start > 0 {
            let again = entries.get(start).is_some_and(|next| {
                next.1 == entries[start - 1].1 && next.2.repeats(&entries[start - 1].2)
            });
            if !again {
                if left == 0 {
                    break;
                }
                left -= 1;
            }
            start -= 1;
        }
        start
    }

    fn show_all(&mut self, entries: Vec<Earlier>) -> io::Result<()> {
        for (_, label, mut entry) in entries {
            self.show(&label, &mut entry)?;
        }
        self.note_repeats()
    }

    fn heading(&mut self, text: &str) -> io::Result<()> {
        // What comes next is shown in full, even if it repeats the entry above the heading.
        self.last = None;
        writeln!(self.out, "-- {text}")
    }

    fn show_new(&mut self) -> io::Result<()> {
        let mut logs = std::mem::take(&mut self.logs);
        for log in &mut logs {
            // A log that can't be read now, such as one being replaced, is there again at a later look.
            let news = log.tail.read().unwrap_or_default();
            if news.restarted {
                if let Some(mut entry) = log.splitter.open.take() {
                    self.show_if_concerned(log.kind, &log.label, &mut entry)?;
                }
                if log.kind == Kind::Game {
                    self.note_repeats()?;
                    writeln!(self.out, "-- The game started")?;
                }
            }
            for line in &news.lines {
                if let Some(mut entry) = log.splitter.push(line) {
                    self.show_if_concerned(log.kind, &log.label, &mut entry)?;
                }
            }
            // Nothing more came since the last look, so this entry is most likely complete.
            if news.lines.is_empty() {
                if let Some(open) = &mut log.splitter.open {
                    self.show_if_concerned(log.kind, &log.label, open)?;
                }
            }
        }
        self.logs = logs;
        if self.noted.elapsed() >= REPEAT_NOTE {
            self.note_repeats()?;
        }
        Ok(())
    }

    fn show_if_concerned(&mut self, kind: Kind, label: &str, entry: &mut Entry) -> io::Result<()> {
        if entry.shown < entry.lines.len() && self.concerns_mod(kind, entry) {
            self.show(label, entry)?;
        }
        Ok(())
    }

    /// Prints the lines of an entry that aren't on screen yet.
    fn show(&mut self, label: &str, entry: &mut Entry) -> io::Result<()> {
        if entry.shown == 0 {
            let again = self
                .last
                .as_ref()
                .is_some_and(|(l, e)| l == label && e.repeats(entry));
            if again {
                self.repeats += 1;
                entry.shown = entry.lines.len();
                return Ok(());
            }
            self.note_repeats()?;
            let mut clock = "";
            if let Some((date, time)) = entry.time.as_deref().and_then(|t| t.split_once(' ')) {
                if date != self.date {
                    writeln!(self.out, "-- {date}")?;
                    self.date = date.into();
                }
                clock = time.split(',').next().unwrap_or("");
            }
            let level = match entry.level {
                "" | "INFO" => String::new(),
                level => format!("{level} "),
            };
            let source = entry.logger.as_deref().unwrap_or(label);
            let message = printable(&entry.lines[0]);
            writeln!(self.out, "{clock:8} [{source}] {level}{message}")?;
        }
        for line in &entry.lines[entry.shown.max(1)..] {
            if !is_native_frame(line) || mentions(line, self.name) {
                writeln!(self.out, "    {}", printable(line))?;
            }
        }
        entry.shown = entry.lines.len();
        self.last = Some((label.into(), entry.clone()));
        Ok(())
    }

    fn note_repeats(&mut self) -> io::Result<()> {
        if self.repeats > 0 {
            let times = if self.repeats == 1 { "time" } else { "times" };
            writeln!(self.out, "    (the same {} more {times})", self.repeats)?;
            self.repeats = 0;
        }
        self.noted = Instant::now();
        Ok(())
    }
}

/// The text comes from mods and their data: keep it from sending control codes to the terminal.
fn printable(line: &str) -> String {
    line.chars()
        .map(|c| if c.is_control() && c != '\t' { ' ' } else { c })
        .collect()
}
