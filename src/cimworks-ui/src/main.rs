// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

//! cimworks-ui (prototype): watches a mod's built UI module and sends every new build to the running game, where
//! samples/HotReload.ToyUi/src/cimworks-hot.js swaps the mod's components without reloading the UI page.

mod module;
mod ws;

use std::fs;
use std::net::{Ipv4Addr, TcpListener, TcpStream};
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant, SystemTime};

const DEFAULT_PORT: u16 = 9777;
const POLL: Duration = Duration::from_millis(40);

const USAGE: &str = "Usage: cimworks-ui <Mod.mjs, or the folder it is in> [--port 9777]

Watches the built UI module and its .css, and sends each new build to the running game.
The mod's development build has to include cimworks-hot.js.";

/// What the page needs to swap to a build.
struct Build {
    number: u32,
    message: String,
}

#[derive(Default)]
struct State {
    build: Option<Build>,
    pages: Vec<TcpStream>,
    sent: Option<Instant>,
}

fn main() -> ExitCode {
    match run() {
        Ok(()) => ExitCode::SUCCESS,
        Err(problem) => {
            eprintln!("{problem}");
            ExitCode::FAILURE
        }
    }
}

fn run() -> Result<(), String> {
    let (target, port) = parse_args(std::env::args().skip(1))?;
    let script = find_module(&target)?;
    let name = script
        .file_stem()
        .unwrap_or_default()
        .to_string_lossy()
        .into_owned();
    // Only this PC can connect.
    let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, port)).map_err(|e| {
        format!("Can't listen on port {port} ({e}). Is cimworks-ui already running?")
    })?;
    println!("Watching {}", script.display());
    println!("Waiting for the game on port {port}. Press Ctrl+C to stop.");

    let state = Arc::new(Mutex::new(State::default()));
    let for_pages = Arc::clone(&state);
    thread::spawn(move || {
        for stream in listener.incoming().flatten() {
            let state = Arc::clone(&for_pages);
            thread::spawn(move || serve(stream, &state));
        }
    });
    watch(&script, &name, &state)
}

fn parse_args(mut args: impl Iterator<Item = String>) -> Result<(PathBuf, u16), String> {
    let mut target = None;
    let mut port = DEFAULT_PORT;
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--port" => {
                port = args
                    .next()
                    .and_then(|p| p.parse().ok())
                    .ok_or("--port needs a number from 1 to 65535")?
            }
            _ if arg.starts_with('-') || target.is_some() => return Err(USAGE.into()),
            _ => target = Some(PathBuf::from(arg)),
        }
    }
    Ok((target.ok_or(USAGE)?, port))
}

fn find_module(target: &Path) -> Result<PathBuf, String> {
    if !target.is_dir() {
        return if target.is_file() {
            Ok(target.into())
        } else {
            Err(format!(
                "{} doesn't exist. Build the UI once first.",
                target.display()
            ))
        };
    }
    let mut modules: Vec<PathBuf> = fs::read_dir(target)
        .map_err(|e| format!("Can't read {}: {e}", target.display()))?
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| path.extension().is_some_and(|e| e == "mjs"))
        .collect();
    match modules.len() {
        1 => Ok(modules.remove(0)),
        n => Err(format!(
            "{} has {n} .mjs files; name the one to watch.",
            target.display()
        )),
    }
}

type Stamp = Option<(SystemTime, u64)>;

fn stamp(path: &Path) -> Stamp {
    let meta = fs::metadata(path).ok()?;
    Some((meta.modified().ok()?, meta.len()))
}

/// Polls two files, which costs nothing and, unlike file notifications, never misses or repeats a change.
fn watch(script: &Path, name: &str, state: &Mutex<State>) -> Result<(), String> {
    let style = script.with_extension("css");
    let look = || (stamp(script), stamp(&style));
    let mut handled = (None, None);
    let mut last = look();
    let mut content = (String::new(), String::new());
    let mut number = 0;
    loop {
        // Act once nothing has changed for a whole poll, so a build that is still being written isn't read.
        let now = look();
        if now == last && now != handled && now.0.is_some() {
            if let Ok(js) = fs::read_to_string(script) {
                handled = now;
                let css = fs::read_to_string(&style).unwrap_or_default();
                if (&js, &css) != (&content.0, &content.1) {
                    match module::module_to_function(&js) {
                        Ok(code) => {
                            number += 1;
                            publish(state, name, number, &code, &css);
                            content = (js, css);
                        }
                        Err(problem) => println!("Can't send {name}: {problem}"),
                    }
                }
            }
        }
        last = now;
        thread::sleep(POLL);
    }
}

fn publish(state: &Mutex<State>, name: &str, number: u32, code: &str, css: &str) {
    // One line of header, then the CSS, then the code. The page counts text in UTF-16 units.
    let message = format!(
        "update {number} {} {name}\n{css}{code}",
        css.encode_utf16().count()
    );
    let mut state = state.lock().unwrap();
    state.sent = Some(Instant::now());
    state
        .pages
        .retain_mut(|page| ws::send_text(page, &message).is_ok());
    if number > 1 {
        let to = if state.pages.is_empty() {
            "no game connected yet"
        } else {
            "sent"
        };
        println!(
            "Build {number}: {} KB, {to}",
            (code.len() + css.len()).div_ceil(1024)
        );
    }
    state.build = Some(Build { number, message });
}

fn serve(mut stream: TcpStream, state: &Mutex<State>) {
    let _ = stream.set_nodelay(true);
    let _ = stream.set_read_timeout(Some(Duration::from_secs(5)));
    if let Err(e) = ws::accept(&stream) {
        println!("Refused a connection: {e}");
        return;
    }
    let _ = stream.set_read_timeout(None);
    let Ok(mut page) = stream.try_clone() else {
        return;
    };
    let _ = page.set_write_timeout(Some(Duration::from_secs(5)));
    {
        // The page may have loaded an older build from disk, so it always gets the current one first.
        let mut state = state.lock().unwrap();
        if let Some(build) = &state.build {
            if ws::send_text(&mut page, &build.message).is_err() {
                return;
            }
            println!("Game connected, sent build {}", build.number);
            state.sent = Some(Instant::now());
        }
        state.pages.push(page);
    }
    while let Ok(Some(text)) = ws::read_text(&mut stream) {
        report(&text, state);
    }
    println!("Game disconnected");
    if let Ok(peer) = stream.peer_addr() {
        state
            .lock()
            .unwrap()
            .pages
            .retain(|p| p.peer_addr().is_ok_and(|a| a != peer));
    }
}

/// Prints what the page says: "shown 3", "error ..." or "reload ...".
fn report(text: &str, state: &Mutex<State>) {
    // The text comes from a running page: keep it from sending control codes to the terminal.
    let text: String = text
        .chars()
        .map(|c| if c.is_control() && c != '\n' { ' ' } else { c })
        .take(4000)
        .collect();
    let (kind, rest) = text.split_once(' ').unwrap_or((&text, ""));
    match kind {
        "shown" => {
            let took = state
                .lock()
                .unwrap()
                .sent
                .map_or(0, |sent| sent.elapsed().as_millis());
            println!("Build {rest} is on screen ({took} ms after sending)");
        }
        "error" => println!("ERROR in the game: {rest}"),
        "reload" => println!("Needs a page reload to show everything: {rest}"),
        _ => println!("Game: {text}"),
    }
}
