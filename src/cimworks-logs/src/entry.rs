// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

//! Splits the game's logs into entries: a message with the stack trace under it.
//!
//! The files in Logs start every entry with "[2026-12-14 19:59:33,881] [ERROR]  ". Player.log repeats their warnings and
//! errors as "[SceneFlow] [ERROR]  ", without a time, between Unity's own output. Exceptions nobody caught are only
//! there, with nothing in front of them. A blank line ends each of these.

const ERRORS: [&str; 4] = ["EMERGENCY", "FATAL", "CRITICAL", "ERROR"];
const OTHERS: [&str; 5] = ["WARN", "INFO", "DEBUG", "TRACE", "VERBOSE"];

#[derive(Clone, Debug, PartialEq)]
pub struct Entry {
    /// "2026-12-14 19:59:33,881", in the files that have it.
    pub time: Option<String>,
    /// Which log an entry in Player.log was repeated from.
    pub logger: Option<String>,
    /// Empty for text without a level.
    pub level: &'static str,
    pub lines: Vec<String>,
    /// How many of the lines are already on screen.
    pub shown: usize,
}

impl Entry {
    fn plain(line: &str) -> Self {
        Entry {
            time: None,
            logger: None,
            level: "",
            lines: vec![line.into()],
            shown: 0,
        }
    }

    fn from_header(line: &str) -> Option<Self> {
        let (first, rest) = bracketed(line)?;
        let (second, message) = bracketed(rest.strip_prefix(' ')?)?;
        let level = ERRORS.iter().chain(&OTHERS).find(|l| **l == second)?;
        let is_time = first.len() == 23 && first.starts_with(|c: char| c.is_ascii_digit());
        Some(Entry {
            time: is_time.then(|| first.into()),
            logger: (!is_time).then(|| first.into()),
            level,
            ..Entry::plain(message.trim_start())
        })
    }

    pub fn is_error(&self) -> bool {
        ERRORS.contains(&self.level) || (self.level.is_empty() && is_exception(&self.lines[0]))
    }

    pub fn is_warning(&self) -> bool {
        self.level == "WARN"
    }

    pub fn mentions(&self, name: &str) -> bool {
        self.lines.iter().any(|l| mentions(l, name))
    }

    /// The same thing logged again, whenever that was.
    pub fn repeats(&self, other: &Entry) -> bool {
        self.level == other.level && self.lines == other.lines
    }
}

/// "[a] b" is "a" and " b".
fn bracketed(text: &str) -> Option<(&str, &str)> {
    text.strip_prefix('[')?.split_once(']')
}

/// "NullReferenceException: Object reference not set..."
fn is_exception(line: &str) -> bool {
    let name = line.split(':').next().unwrap_or("");
    name.ends_with("Exception") && !name.contains(char::is_whitespace)
}

/// True if the name is in there as a whole word: "Traffic" isn't in "AITrafficRules", but is in "Traffic.Mod".
pub fn mentions(text: &str, name: &str) -> bool {
    let (text, name) = (text.to_ascii_lowercase(), name.to_ascii_lowercase());
    let in_word = |c: char| c.is_alphanumeric() || c == '_';
    text.match_indices(&name).any(|(at, _)| {
        !text[..at].ends_with(in_word) && !text[at + name.len()..].starts_with(in_word)
    })
}

/// A frame of native code, such as "0x00007ffb800fc90d (UnityPlayer) UnityMain".
pub fn is_native_frame(line: &str) -> bool {
    line.starts_with("0x")
}

/// Puts the lines of one log back together into entries.
pub struct Splitter {
    /// Player.log, of which only the errors are kept.
    is_game_log: bool,
    /// The entry that more lines may still belong to.
    pub open: Option<Entry>,
}

impl Splitter {
    pub fn new(is_game_log: bool) -> Self {
        Splitter {
            is_game_log,
            open: None,
        }
    }

    /// Takes the next line. Returns the entry before it, if this line ends that one.
    pub fn push(&mut self, line: &str) -> Option<Entry> {
        // Within an open error, an exception is the cause of that error.
        let start = Entry::from_header(line).or_else(|| {
            (self.is_game_log && self.open.is_none() && is_exception(line))
                .then(|| Entry::plain(line))
        });
        if let Some(entry) = start {
            let done = self.open.take();
            self.open = (!self.is_game_log || entry.is_error()).then_some(entry);
            return done;
        }
        if self.is_game_log && line.trim().is_empty() {
            return self.open.take();
        }
        match &mut self.open {
            Some(entry) => entry.lines.push(line.into()),
            None if !self.is_game_log => self.open = Some(Entry::plain(line)),
            None => {}
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn split(is_game_log: bool, text: &str) -> Vec<Entry> {
        let mut splitter = Splitter::new(is_game_log);
        let mut entries: Vec<Entry> = text.lines().filter_map(|l| splitter.push(l)).collect();
        entries.extend(splitter.open);
        entries
    }

    #[test]
    fn a_stack_trace_belongs_to_its_message() {
        let entries = split(
            false,
            "[2026-12-14 19:59:32,412] [INFO]  MyMod: carried 47 value(s) over\n\
             [2026-12-14 19:59:33,881] [ERROR]  Hot reload of MyMod.dll failed\n\
             Exception: test\n  at MyMod.Systems.A.OnCreate () [0x000a1] in A.cs:46\n\
             [2026-12-14 20:01:26,531] [WARN]  [dev] later",
        );
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[0].time.as_deref(), Some("2026-12-14 19:59:32,412"));
        assert_eq!(entries[1].lines.len(), 3);
        assert!(entries[1].is_error() && !entries[0].is_error());
        assert_eq!(entries[2].lines, ["[dev] later"]);
        assert!(entries[2].is_warning());
    }

    #[test]
    fn only_errors_are_taken_from_the_game_log() {
        let entries = split(
            true,
            "Unloading 0 unused Assets\n[UI] [WARN]  dashed is not supported\nRemoved extra renter\n\
             NullReferenceException: Object reference not set\n  at MyMod.B.OnUpdate ()\nGame.UpdateSystem:Update()\n\
             \nTotal: 435 ms\n\
             [SceneFlow] [CRITICAL]  System update error during GameSimulation->B:\n\
             System.Exception: inner\n  at MyMod.B.OnUpdate ()\n\nUnloading",
        );
        assert_eq!(entries.len(), 2);
        assert_eq!(entries[0].lines.len(), 3);
        assert_eq!(entries[1].logger.as_deref(), Some("SceneFlow"));
        assert_eq!(entries[1].lines.len(), 3); // the exception is part of the error above it
    }

    #[test]
    fn names_match_as_whole_words() {
        assert!(mentions("at MyMod.Systems.A:OnUpdate()", "MyMod"));
        assert!(mentions("coui://ui-mods/MyMod.mjs", "mymod"));
        assert!(mentions("Reloaded MyMod.dll as MyMod.hot2", "MyMod"));
        assert!(!mentions("at MyModTools.A:OnUpdate()", "MyMod"));
        assert!(!mentions("AITrafficRules.Mod", "Traffic"));
        assert!(mentions("AITrafficRules met Traffic", "Traffic"));
    }

    #[test]
    fn sentences_about_exceptions_are_not_exceptions() {
        assert!(is_exception("System.IndexOutOfRangeException: Index 5"));
        assert!(!is_exception("Caught an Exception: never mind"));
        assert!(!is_exception("Rethrow as TypeInitializationException: x"));
    }
}
