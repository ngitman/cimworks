// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

//! Reads what was added to a file since the last look, and notices when the game started the file again.

use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};
use std::path::PathBuf;

/// A log that repeats an error every frame gets huge. Nobody reads further back than this.
const MOST: u64 = 8 * 1024 * 1024;
/// How much of the text before our place has to be the same for it to still be the same file.
const CHECKED: usize = 64;

pub struct Tail {
    path: PathBuf,
    place: u64,
    /// The last bytes before our place.
    before: Vec<u8>,
    /// A line that isn't complete yet.
    partial: Vec<u8>,
}

#[derive(Debug, Default, PartialEq)]
pub struct News {
    pub lines: Vec<String>,
    /// The file was replaced or emptied, so these lines are from its start.
    pub restarted: bool,
}

impl Tail {
    pub fn new(path: PathBuf) -> Self {
        Tail {
            path,
            place: 0,
            before: Vec::new(),
            partial: Vec::new(),
        }
    }

    /// The lines completed since the last call. The file is only open during the call, and shared with any other use.
    pub fn read(&mut self) -> io::Result<News> {
        let mut file = File::open(&self.path)?;
        let length = file.metadata()?.len();
        let restarted = self.place > 0 && !self.is_same_file(&mut file, length)?;
        if restarted {
            self.place = 0;
            self.before.clear();
            self.partial.clear();
        }

        let skips = length - self.place > MOST;
        if skips {
            self.place = length - MOST;
            self.partial.clear();
        }
        file.seek(SeekFrom::Start(self.place))?;
        let mut added = Vec::new();
        file.take(MOST).read_to_end(&mut added)?;
        self.place += added.len() as u64;
        self.before
            .extend(&added[added.len().saturating_sub(CHECKED)..]);
        self.before
            .drain(..self.before.len().saturating_sub(CHECKED));
        if skips {
            // We landed in the middle of a line.
            let start = added.iter().position(|b| *b == b'\n').map_or(0, |i| i + 1);
            added.drain(..start);
        }

        self.partial.extend(added);
        let complete = self
            .partial
            .iter()
            .rposition(|b| *b == b'\n')
            .map_or(0, |i| i + 1);
        let lines = String::from_utf8_lossy(&self.partial[..complete])
            .lines()
            .map(Into::into)
            .collect();
        self.partial.drain(..complete);
        Ok(News { lines, restarted })
    }

    /// The last line, if the file doesn't end with a line break.
    pub fn rest(&mut self) -> Option<String> {
        let rest = std::mem::take(&mut self.partial);
        (!rest.is_empty()).then(|| String::from_utf8_lossy(&rest).into_owned())
    }

    /// The game starts its logs again at every launch. By the next look, the new file can already be longer than the old
    /// one was, so its length isn't enough to tell.
    fn is_same_file(&self, file: &mut File, length: u64) -> io::Result<bool> {
        if length < self.place {
            return Ok(false);
        }
        let mut now = vec![0; self.before.len()];
        file.seek(SeekFrom::Start(self.place - now.len() as u64))?;
        file.read_exact(&mut now)?;
        Ok(now == self.before)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::io::Write;

    struct Scratch(PathBuf);

    impl Scratch {
        fn new(name: &str) -> Self {
            let file = format!("cimworks-logs-{}-{name}.log", std::process::id());
            Scratch(std::env::temp_dir().join(file))
        }

        fn add(&self, text: &[u8]) {
            let mut file = File::options()
                .create(true)
                .append(true)
                .open(&self.0)
                .unwrap();
            file.write_all(text).unwrap();
        }
    }

    impl Drop for Scratch {
        fn drop(&mut self) {
            let _ = fs::remove_file(&self.0);
        }
    }

    #[test]
    fn reads_only_what_is_new_and_complete() {
        let log = Scratch::new("new");
        let mut tail = Tail::new(log.0.clone());
        assert!(tail.read().is_err()); // not there yet
        log.add("one\r\ntwo\r\nth".as_bytes());
        assert_eq!(tail.read().unwrap().lines, ["one", "two"]);
        log.add(&"ré".as_bytes()[..2]); // cut in the middle of the é
        assert!(tail.read().unwrap().lines.is_empty());
        log.add(&"ré\n".as_bytes()[2..]);
        assert_eq!(tail.read().unwrap().lines, ["thré"]);
        assert_eq!(tail.read().unwrap(), News::default());
        log.add(b"end");
        tail.read().unwrap();
        assert_eq!(tail.rest().as_deref(), Some("end"));
        assert_eq!(tail.rest(), None);
    }

    #[test]
    fn notices_a_new_file_even_if_it_is_longer() {
        let log = Scratch::new("restart");
        let mut tail = Tail::new(log.0.clone());
        log.add(b"old session\n");
        tail.read().unwrap();

        fs::write(&log.0, "new\n").unwrap();
        let news = tail.read().unwrap();
        assert!(news.restarted);
        assert_eq!(news.lines, ["new"]);

        fs::write(&log.0, "a third session\nthat is longer already\n").unwrap();
        let news = tail.read().unwrap();
        assert!(news.restarted);
        assert_eq!(news.lines.len(), 2);
        assert!(!tail.read().unwrap().restarted);
    }

    #[test]
    fn starts_near_the_end_of_a_huge_file() {
        let log = Scratch::new("huge");
        let line = [b"x".repeat(1023), b"\n".to_vec()].concat();
        log.add(&line.repeat(MOST as usize / line.len() + 100));
        log.add(b"last\n");
        let lines = Tail::new(log.0.clone()).read().unwrap().lines;
        assert_eq!(lines.last().unwrap(), "last");
        assert!(lines.iter().rev().skip(1).all(|l| l.len() == 1023));
    }
}
