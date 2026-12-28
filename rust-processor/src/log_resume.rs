// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Byte-offset resume points supplement the public line-count positions. File identities include
//! the device, so a remount refuses a resume. If the sidecar is missing or invalidated, one pass
//! uses the line skip and writes a fresh sidecar.

use crate::log_purge::{file_identity, FileIdentity};
use crate::log_reader::{open_file_shared_read, LogFileReader};
use anyhow::Result;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};

pub const RESUME_SCHEMA_VERSION: u32 = 1;
/// Bytes hashed immediately before a saved offset to detect a rewritten file.
pub const TAIL_CRC_BYTES: u64 = 4096;

#[derive(Serialize, Deserialize, Clone, Debug, PartialEq, Eq)]
pub struct FileMark {
    pub identity: FileIdentity,
    pub len: u64,
    pub records: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub offset: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tail_crc: Option<u32>,
    /// The member would not open, so none of its records were imported. A pass that resumes
    /// past it never opens it again, so the mark carries that forward.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub unread: bool,
    /// The member could not be read after the pass that saved its records, so it can hold newer
    /// ones. Passes that go past it count it as left unread until it answers again.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub may_hold_unread: bool,
}

#[derive(Serialize, Deserialize, Clone, Debug, PartialEq, Eq)]
pub struct StemResume {
    pub position: u64,
    pub older_files: Vec<FileMark>,
    pub file_identity: FileIdentity,
    pub offset: u64,
    pub file_records: u64,
    pub tail_crc: u32,
}

impl StemResume {
    /// The records the position counts in the log `marks_of_logs` gave `mark` for.
    pub fn records(&self, mark: usize) -> u64 {
        self.older_files
            .get(mark)
            .map_or(self.file_records, |older| older.records)
    }

    /// The mark for a pass that goes past the log without reading it. The last read log can hold
    /// lines that came after the part that was read.
    pub fn mark(&self, mark: usize) -> FileMark {
        self.older_files
            .get(mark)
            .cloned()
            .unwrap_or_else(|| FileMark {
                identity: self.file_identity.clone(),
                len: self.offset,
                records: self.file_records,
                offset: Some(self.offset),
                tail_crc: Some(self.tail_crc),
                unread: false,
                may_hold_unread: true,
            })
    }
}

#[derive(Serialize, Deserialize, Clone, Debug, Default, PartialEq, Eq)]
pub struct ResumeFile {
    pub schema_version: u32,
    pub stems: BTreeMap<String, StemResume>,
}

pub struct ResumePoint {
    pub file_index: usize,
    pub offset: u64,
    pub records_before: u64,
    pub older_files: Vec<FileMark>,
}

pub fn load(path: &Path) -> ResumeFile {
    read(path).unwrap_or_else(|error| {
        eprintln!(
            "Warning: resume file {} unreadable ({}); using the line position",
            path.display(),
            error
        );
        ResumeFile::default()
    })
}

/// Reads the record and returns the error of a file that is there and cannot be read. A missing
/// file is an empty record, and so is a damaged one: it would otherwise stop every later pass.
pub fn read(path: &Path) -> std::io::Result<ResumeFile> {
    let contents = match std::fs::read(path) {
        Ok(contents) => contents,
        // A first pass and a reset log position both leave no file, so its absence is normal.
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            return Ok(ResumeFile::default());
        }
        Err(error) => return Err(error),
    };
    let file = match serde_json::from_slice::<ResumeFile>(&contents) {
        Ok(file) => file,
        Err(error) => {
            eprintln!(
                "Warning: resume file {} unparseable ({}); using the line position",
                path.display(),
                error
            );
            return Ok(ResumeFile::default());
        }
    };
    if file.schema_version != RESUME_SCHEMA_VERSION {
        eprintln!(
            "Warning: resume file {} has schema version {}; using the line position",
            path.display(),
            file.schema_version
        );
        return Ok(ResumeFile::default());
    }
    Ok(file)
}

pub fn save(path: &Path, file: &ResumeFile) -> Result<()> {
    let mut saved = file.clone();
    saved.schema_version = RESUME_SCHEMA_VERSION;
    crate::progress_utils::write_progress_json(path, &saved)
}

/// Hashes the bytes immediately before an offset into the log's text, which for a compressed log
/// is an offset into its uncompressed bytes. A log with fewer bytes is an error.
pub fn tail_crc(path: &Path, offset: u64) -> std::io::Result<u32> {
    if plain(path) {
        let mut file = std::fs::File::open(path)?;
        return tail_crc_of(&mut file, offset);
    }
    let mut reader = LogFileReader::open(path).map_err(std::io::Error::other)?;
    let mut line = Vec::new();
    let mut tail = Vec::new();
    let mut left = offset;
    while left > 0 {
        line.clear();
        let bytes = reader
            .read_until_newline(&mut line)
            .map_err(std::io::Error::other)? as u64;
        if bytes == 0 {
            return Err(std::io::ErrorKind::UnexpectedEof.into());
        }
        line.truncate(bytes.min(left) as usize);
        push_tail(&mut tail, &line);
        left -= line.len() as u64;
    }
    Ok(crc32fast::hash(&tail))
}

/// Adds the next bytes of a log to `tail`, which keeps only the ones `tail_crc` hashes.
pub fn push_tail(tail: &mut Vec<u8>, bytes: &[u8]) {
    tail.extend_from_slice(bytes);
    let surplus = tail.len().saturating_sub(TAIL_CRC_BYTES as usize);
    tail.drain(..surplus);
}

/// Hashes the bytes immediately before an offset on an already opened file.
pub fn tail_crc_of(file: &mut std::fs::File, offset: u64) -> std::io::Result<u32> {
    let size = offset.min(TAIL_CRC_BYTES);
    file.seek(SeekFrom::Start(offset - size))?;
    let mut bytes = vec![0; size as usize];
    file.read_exact(&mut bytes)?;
    Ok(crc32fast::hash(&bytes))
}

/// The identity `refused` holds for a log whose status cannot be read.
fn refused_identity<'a>(
    refused: &'a [(PathBuf, FileIdentity)],
    path: &Path,
) -> Option<&'a FileIdentity> {
    refused
        .iter()
        .find(|(log, _)| log == path)
        .map(|(_, identity)| identity)
}

/// `refused` holds the logs whose status cannot be read. Nothing can compare their bytes, so one
/// counts as the log with its identity, and the pass goes past it instead of starting over.
pub fn resume_point(
    entry: &StemResume,
    start_position: u64,
    files: &[PathBuf],
    refused: &[(PathBuf, FileIdentity)],
) -> Option<ResumePoint> {
    if entry.position != start_position {
        return None;
    }

    let file_index = files.iter().position(|path| {
        plain(path)
            && match refused_identity(refused, path) {
                Some(identity) => identity == &entry.file_identity,
                None => file_identity(path).ok().as_ref() == Some(&entry.file_identity),
            }
    })?;
    if file_index > entry.older_files.len() {
        return None;
    }

    let suffix_start = entry.older_files.len() - file_index;
    let mut older_files = entry.older_files[suffix_start..].to_vec();
    for (path, mark) in files[..file_index].iter().zip(&mut older_files) {
        if let Some(identity) = refused_identity(refused, path) {
            if identity != &mark.identity {
                return None;
            }
            continue;
        }
        let identity = file_identity(path).ok()?;
        let len = std::fs::metadata(path).ok()?.len();
        // Once it opens again it is read on when it is longer than the part that was read.
        mark.may_hold_unread &= open_file_shared_read(path).is_err();
        let unchanged = if mark.may_hold_unread {
            len >= mark.len || !plain(path)
        } else {
            len == mark.len && proof_holds(mark, path, false)
        };
        if identity != mark.identity || !unchanged {
            return None;
        }
    }

    let target = &files[file_index];
    if refused_identity(refused, target).is_none()
        && (std::fs::metadata(target).ok()?.len() < entry.offset
            || tail_crc(target, entry.offset).ok()? != entry.tail_crc)
    {
        return None;
    }

    Some(ResumePoint {
        file_index,
        offset: entry.offset,
        records_before: older_files.iter().map(|mark| mark.records).sum::<u64>()
            + entry.file_records,
        older_files,
    })
}

fn plain(path: &Path) -> bool {
    !matches!(
        path.extension().and_then(|value| value.to_str()),
        Some("gz" | "zst")
    )
}

/// A mark saved with a hash names a file only while that file still hashes the same: the file
/// system hands a deleted log's number to a new log, which can reach the same length. A hash that
/// cannot be read is no evidence for the mark, and `unreadable_counts` says whether it also counts
/// against it: a caller that decides what to skip passes false, because a log that will not open
/// may be a new one; the caller that runs after a member failed to open passes true.
fn proof_holds(mark: &FileMark, path: &Path, unreadable_counts: bool) -> bool {
    let (Some(offset), Some(expected_crc)) = (mark.offset, mark.tail_crc) else {
        return true;
    };
    plain(path)
        && match tail_crc(path, offset) {
            Ok(crc) => crc == expected_crc,
            Err(_) => unreadable_counts,
        }
}

fn mark_matches(mark: &FileMark, path: &Path, identity: &FileIdentity, len: u64) -> bool {
    if identity != &mark.identity {
        return false;
    }
    if len == mark.len {
        return proof_holds(mark, path, false);
    }
    if len <= mark.len || !plain(path) {
        return false;
    }
    let (Some(offset), Some(expected_crc)) = (mark.offset, mark.tail_crc) else {
        return false;
    };
    offset <= mark.len && len >= offset && tail_crc(path, offset).ok() == Some(expected_crc)
}

pub fn target_matches(entry: &StemResume, path: &Path, identity: &FileIdentity, len: u64) -> bool {
    plain(path)
        && identity == &entry.file_identity
        && len >= entry.offset
        && tail_crc(path, entry.offset).ok() == Some(entry.tail_crc)
}

/// Whether a log with this identity and length is the one saved mark `mark` stands for, where the
/// mark has no bytes to compare: it never opened, it was empty, or it is compressed and its length
/// on disk stands in for the hash.
fn identity_matches(entry: &StemResume, mark: usize, identity: &FileIdentity, len: u64) -> bool {
    let saved = entry.mark(mark);
    identity == &saved.identity
        && (saved.unread || saved.offset == Some(0) || (saved.offset.is_none() && len == saved.len))
}

/// Which saved mark each log of a stem stands for, oldest log first: an index into `older_files`,
/// and `older_files.len()` for the last read log. None is a log the record does not name.
///
/// logrotate gives a log it compresses or copies a new identity, and some mounts give every log a
/// new one, so such a log is found by its uncompressed bytes. The file system hands a deleted log's
/// number to a new log, so a match by identity alone also has to keep the order the marks have.
pub fn marks_of_logs(
    entry: &StemResume,
    files: &[PathBuf],
    refused: &[(PathBuf, FileIdentity)],
) -> Vec<Option<usize>> {
    let last = entry.older_files.len();
    // A refused log has no length.
    let listed: Vec<(Option<FileIdentity>, Option<u64>)> = files
        .iter()
        .map(|path| match refused_identity(refused, path) {
            Some(identity) => (Some(identity.clone()), None),
            None => (
                file_identity(path).ok(),
                std::fs::metadata(path)
                    .ok()
                    .map(|attributes| attributes.len()),
            ),
        })
        .collect();
    let hashed = |mark: usize| {
        let offset = entry
            .older_files
            .get(mark)
            .map_or(Some(entry.offset), |older| older.offset);
        offset.is_some_and(|offset| offset > 0)
    };

    let mut proven: Vec<Option<usize>> = files
        .iter()
        .zip(&listed)
        .map(|(path, listed)| {
            let (Some(identity), Some(len)) = listed else {
                return None;
            };
            (0..=last).filter(|mark| hashed(*mark)).find(|mark| {
                match entry.older_files.get(*mark) {
                    Some(older) => mark_matches(older, path, identity, *len),
                    None => target_matches(entry, path, identity, *len),
                }
            })
        })
        .collect();

    // logrotate deletes the oldest log first, so every log after a named one is still there and two
    // named logs are at least as far apart as their marks. A purge that deletes the last read log
    // leaves a mark of no records without one.
    let fits = |named: &[Option<usize>], index: usize, mark: usize| {
        let before = (0..index)
            .rev()
            .find_map(|at| named[at].map(|older| (at, older)));
        let after = (index + 1..files.len()).find_map(|at| named[at].map(|newer| (at, newer)));
        let newest = last - usize::from(entry.file_records == 0 && last > 0);
        before.is_none_or(|(at, older)| mark > older && mark - older <= index - at)
            && match after {
                Some((at, newer)) => mark < newer && newer - mark <= at - index,
                None => newest.saturating_sub(mark) < files.len() - index,
            }
    };
    // Adds the matches by identity alone. A compressed log was saved without a hash, so under a new
    // identity its length names it, once the bytes of a newer log show that the saved logs are here.
    let with_identities = |proven: &[Option<usize>]| {
        let mut named = proven.to_vec();
        for index in 0..files.len() {
            if let (None, (Some(identity), Some(len))) = (named[index], &listed[index]) {
                named[index] = (0..=last).find(|mark| {
                    fits(&named, index, *mark)
                        && (identity_matches(entry, *mark, identity, *len)
                            || (!plain(&files[index])
                                && proven.iter().flatten().any(|newer| newer > mark)
                                && entry.older_files.get(*mark).is_some_and(|older| {
                                    !older.unread && older.offset.is_none() && older.len == *len
                                })))
                });
            }
        }
        // A log that cannot be read has only its number to show. When a log before it has no mark,
        // or the last read log is gone, a new log took the number of a deleted one.
        let last_left = entry.file_records == 0 || named.contains(&Some(last));
        for index in (0..files.len()).rev() {
            let (None, (Some(identity), len)) = (named[index], &listed[index]) else {
                continue;
            };
            let older_named = (0..index).all(|at| named[at].is_some() || listed[at].1.is_none());
            named[index] = (0..=last).find(|mark| {
                let saved = entry.mark(*mark);
                // The saved length counts text, which the length of a compressed log does not.
                let unreadable = len.is_none_or(|len| {
                    hashed(*mark)
                        && (len >= saved.len || !plain(&files[index]))
                        && open_file_shared_read(&files[index]).is_err()
                });
                identity == &saved.identity
                    && fits(&named, index, *mark)
                    && (*mark == last || (older_named && last_left))
                    && unreadable
            });
        }
        named
    };

    // A log is read, and a compressed one decompressed, only while a saved hash is missing its log:
    // first the logs no identity names, newest first, because logrotate compresses the newest.
    let mut missing: Vec<usize> = (0..=last)
        .filter(|mark| hashed(*mark) && !proven.contains(&Some(*mark)))
        .collect();
    let named = with_identities(&proven);
    let mut search: Vec<usize> = (0..files.len()).rev().collect();
    search.sort_by_key(|index| named[*index].is_some());
    for index in search {
        let path = &files[index];
        if proven[index].is_some() || listed[index].1.is_none() {
            continue;
        }
        let found = missing.iter().rposition(|mark| {
            fits(&proven, index, *mark) && {
                let (offset, len, crc) = match entry.older_files.get(*mark) {
                    Some(older) => (older.offset, older.len, older.tail_crc),
                    None => (Some(entry.offset), entry.offset, Some(entry.tail_crc)),
                };
                offset.is_some_and(|offset| {
                    tail_crc(path, offset).ok() == crc
                        && (len == offset || tail_crc(path, len).is_ok())
                })
            }
        });
        if let Some(found) = found {
            proven[index] = Some(missing.remove(found));
        }
    }

    let mut named = with_identities(&proven);
    // A log that was empty when it was read, or that never opened, has no bytes to compare. It
    // stands directly before the log of the next mark.
    for (mark, older) in entry.older_files.iter().enumerate().rev() {
        if !(older.unread || older.offset == Some(0)) || named.contains(&Some(mark)) {
            continue;
        }
        let next = named.iter().position(|named| *named == Some(mark + 1));
        if let Some(index) = next.and_then(|next| next.checked_sub(1)) {
            named[index].get_or_insert(mark);
        }
    }
    // A refused symbolic link carries no target identity, so keep it aligned with an unmatched
    // mark when an adjacent log is already matched to that mark's neighbor.
    for index in 0..files.len() {
        if named[index].is_some()
            || !listed[index]
                .0
                .as_ref()
                .is_some_and(crate::log_purge::is_link_identity)
        {
            continue;
        }
        named[index] = (0..=last).find(|mark| {
            !named.contains(&Some(*mark))
                && fits(&named, index, *mark)
                && (named.get(index + 1) == Some(&Some(*mark + 1))
                    || (index > 0 && *mark > 0 && named[index - 1] == Some(*mark - 1)))
        });
    }
    named
}

/// `marks_of_logs` for a position that may not be the record's. A removal can move the position
/// away from the record, and its counts are then of no use. Only a log that would not open keeps
/// its mark: it added nothing to the position, whatever the position is now.
pub fn marks_for_position(
    entry: &StemResume,
    position: Option<u64>,
    files: &[PathBuf],
    refused: &[(PathBuf, FileIdentity)],
) -> Vec<Option<usize>> {
    let mut named = marks_of_logs(entry, files, refused);
    if position != Some(entry.position) {
        for mark in &mut named {
            *mark = mark.filter(|mark| {
                entry
                    .older_files
                    .get(*mark)
                    .is_some_and(|older| older.unread)
            });
        }
    }
    named
}

/// The records the position counts in the named logs after the one at `index`. A log the record
/// does not name takes no line from them.
pub fn records_after(entry: &StemResume, named: &[Option<usize>], index: usize) -> u64 {
    named[index + 1..]
        .iter()
        .flatten()
        .map(|mark| entry.records(*mark))
        .sum()
}

/// Returns the saved record count that is proven absent before the earliest surviving anchor.
/// With no anchor left, a rotation may have deleted read records and renamed unread ones, so
/// none of the position is proven and the whole of it counts: readers start from the series
/// start and the duplicate check absorbs the records read again.
pub fn deleted_prefix_records(
    entry: &StemResume,
    files: &[PathBuf],
    refused: &[(PathBuf, FileIdentity)],
) -> u64 {
    proven_deleted_records(entry, files, refused).unwrap_or(entry.position)
}

/// Returns the saved record count proven absent before the earliest surviving anchor, or None
/// when no saved log or saved current log is left to prove where the importer stopped.
pub fn proven_deleted_records(
    entry: &StemResume,
    files: &[PathBuf],
    refused: &[(PathBuf, FileIdentity)],
) -> Option<u64> {
    deleted_records(entry, &marks_of_logs(entry, files, refused))
}

/// The first mark whose log is left. A log that gave no records does not show which are gone.
fn first_left(entry: &StemResume, named: &[Option<usize>]) -> Option<usize> {
    let last = entry.older_files.len();
    named
        .iter()
        .flatten()
        .copied()
        .filter(|mark| *mark == last || entry.records(*mark) > 0)
        .min()
}

/// `proven_deleted_records` for logs `marks_of_logs` already named.
pub fn deleted_records(entry: &StemResume, named: &[Option<usize>]) -> Option<u64> {
    let last = entry.older_files.len();
    named.iter().flatten().next()?;
    let older = first_left(entry, named).unwrap_or(last);
    let read_last = if named.contains(&Some(last)) {
        0
    } else {
        entry.file_records
    };
    Some((0..older).map(|mark| entry.records(mark)).sum::<u64>() + read_last)
}

/// The record after a purge took `removed` records off the position. `rewritten` holds, for each
/// log the purge changed, its mark and what stands for the log now: None when the log is gone.
pub fn entry_after_rewrite(
    entry: &StemResume,
    named: &[Option<usize>],
    rewritten: Vec<(usize, Option<FileMark>)>,
    removed: u64,
) -> StemResume {
    let last = entry.older_files.len();
    let mut after = entry.clone();
    after.position = entry.position.saturating_sub(removed);
    // The records of logs logrotate deleted leave the position with the first line the purge
    // takes off it, so the next pass must not take them off again.
    let mut gone: Vec<usize> = if removed > 0 {
        (0..first_left(entry, named).unwrap_or(last))
            .chain([last])
            .filter(|mark| !named.contains(&Some(*mark)))
            .collect()
    } else {
        Vec::new()
    };
    for (mark, now) in rewritten {
        match (now, after.older_files.get_mut(mark)) {
            (Some(now), Some(older)) => *older = now,
            (Some(now), None) => {
                after.file_identity = now.identity;
                after.offset = now.offset.unwrap_or(0);
                after.file_records = now.records;
                after.tail_crc = now.tail_crc.unwrap_or(0);
            }
            (None, _) => gone.push(mark),
        }
    }
    if gone.contains(&last) {
        after.file_records = 0;
    }
    let mut mark = 0;
    after.older_files.retain(|_| {
        mark += 1;
        !gone.contains(&(mark - 1))
    });
    after
}

/// Returns a saved record count only when the observed member proves the saved boundary.
pub fn mark_records(
    entry: &StemResume,
    path: &Path,
    identity: &FileIdentity,
    len: u64,
    prefix_matched: bool,
) -> Option<u64> {
    if let Some(mark) = entry
        .older_files
        .iter()
        .find(|mark| &mark.identity == identity)
    {
        return ((len == mark.len && proof_holds(mark, path, true))
            || (len > mark.len && prefix_matched))
            .then_some(mark.records);
    }
    (identity == &entry.file_identity && prefix_matched).then_some(entry.file_records)
}

/// Chooses the sidecar entry retained after a stem finishes or freezes.
pub fn entry_after_run(
    previous: Option<&StemResume>,
    fresh: Option<StemResume>,
    frozen: bool,
    published: u64,
    start: u64,
) -> Option<StemResume> {
    if frozen && published == start {
        previous.cloned()
    } else {
        fresh
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn write(path: &Path, contents: &[u8]) -> FileMark {
        std::fs::write(path, contents).expect("write resume fixture");
        FileMark {
            identity: file_identity(path).expect("read resume fixture identity"),
            len: contents.len() as u64,
            records: contents.iter().filter(|byte| **byte == b'\n').count() as u64,
            offset: None,
            tail_crc: None,
            unread: false,
            may_hold_unread: false,
        }
    }

    fn write_gzip(path: &Path, contents: &[u8]) {
        let file = std::fs::File::create(path).expect("create compressed fixture");
        let mut encoder = flate2::write::GzEncoder::new(file, flate2::Compression::default());
        std::io::Write::write_all(&mut encoder, contents).expect("write compressed fixture");
        encoder.finish().expect("finish compressed fixture");
    }

    fn entry(path: &Path, position: u64, offset: u64) -> StemResume {
        StemResume {
            position,
            older_files: Vec::new(),
            file_identity: file_identity(path).expect("read resume fixture identity"),
            offset,
            file_records: 2,
            tail_crc: tail_crc(path, offset).expect("hash resume fixture"),
        }
    }

    #[test]
    fn resume_requires_position_identity_size_and_tail() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let path = directory.path().join("access.log");
        std::fs::write(&path, b"one\ntwo\nthree\n").expect("write resume fixture");
        let saved = entry(&path, 2, 8);

        assert!(resume_point(&saved, 3, std::slice::from_ref(&path), &[]).is_none());

        std::fs::write(&path, b"short\n").expect("truncate resume fixture");
        assert!(resume_point(&saved, 2, std::slice::from_ref(&path), &[]).is_none());

        std::fs::write(&path, b"ONE\ntwo\nthree\n").expect("rewrite resume fixture");
        assert!(resume_point(&saved, 2, std::slice::from_ref(&path), &[]).is_none());
    }

    #[test]
    fn resume_accepts_a_suffix_after_oldest_files_are_deleted() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let oldest = directory.path().join("access.log.2");
        let older = directory.path().join("access.log.1");
        let current = directory.path().join("access.log");
        let oldest_mark = write(&oldest, b"oldest\n");
        let older_mark = write(&older, b"older\n");
        std::fs::write(&current, b"one\ntwo\nthree\n").expect("write current fixture");
        let mut saved = entry(&current, 4, 8);
        saved.older_files = vec![oldest_mark, older_mark.clone()];
        std::fs::remove_file(&oldest).expect("remove oldest fixture");

        let point = resume_point(&saved, 4, &[older, current], &[]).expect("resume from suffix");

        assert_eq!(point.file_index, 1);
        assert_eq!(
            point.records_before,
            older_mark.records + saved.file_records
        );
        assert_eq!(point.older_files, vec![older_mark]);
    }

    #[test]
    fn resume_rejects_compressed_target_and_changed_older_member() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let older = directory.path().join("access.log.1");
        let current = directory.path().join("access.log");
        let older_mark = write(&older, b"older\n");
        std::fs::write(&current, b"one\ntwo\n").expect("write current fixture");
        let mut saved = entry(&current, 3, 8);
        saved.older_files = vec![older_mark];
        std::fs::write(&older, b"changed\n").expect("replace older fixture");
        assert!(resume_point(&saved, 3, &[older, current], &[]).is_none());

        let compressed = directory.path().join("access.log.gz");
        write_gzip(&compressed, b"one\ntwo\n");
        let compressed_saved = entry(&compressed, 2, 8);
        assert!(resume_point(&compressed_saved, 2, &[compressed], &[]).is_none());
    }

    #[test]
    fn deleted_prefix_counts_only_missing_oldest_marks() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let first = directory.path().join("access.log.3");
        let second = directory.path().join("access.log.2");
        let current = directory.path().join("access.log");
        let first_mark = write(&first, b"1\n2\n3\n4\n5\n");
        let second_mark = write(&second, b"1\n2\n3\n");
        std::fs::write(&current, b"now\n").expect("write current fixture");
        let mut saved = entry(&current, 9, 4);
        saved.older_files = vec![first_mark.clone(), second_mark.clone()];

        assert_eq!(
            deleted_prefix_records(
                &saved,
                &[first.clone(), second.clone(), current.clone()],
                &[]
            ),
            0
        );
        std::fs::remove_file(&first).expect("remove oldest fixture");
        assert_eq!(
            deleted_prefix_records(&saved, &[second.clone(), current.clone()], &[]),
            first_mark.records
        );
        std::fs::remove_file(&second).expect("remove remaining rotation");
        assert_eq!(
            deleted_prefix_records(&saved, std::slice::from_ref(&current), &[]),
            first_mark.records + second_mark.records
        );
    }

    #[test]
    fn mark_records_finds_older_resume_and_unknown_identities() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let older = directory.path().join("access.log.1");
        let current = directory.path().join("access.log");
        let unknown = directory.path().join("unknown.log");
        let older_mark = write(&older, b"old\n");
        std::fs::write(&current, b"one\ntwo\n").expect("write current fixture");
        std::fs::write(&unknown, b"unknown\n").expect("write unknown fixture");
        let mut saved = entry(&current, 3, 8);
        saved.older_files = vec![older_mark.clone()];

        assert_eq!(
            mark_records(&saved, &older, &older_mark.identity, older_mark.len, false),
            Some(1)
        );
        assert_eq!(
            mark_records(&saved, &current, &saved.file_identity, 8, true),
            Some(2)
        );
        assert_eq!(
            mark_records(
                &saved,
                &unknown,
                &file_identity(&unknown).expect("read unknown identity"),
                8,
                false,
            ),
            None
        );
    }

    #[test]
    fn deleted_prefix_requires_a_surviving_anchor() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let older = directory.path().join("access.log.1");
        let current = directory.path().join("access.log");
        let moved_older = directory.path().join("saved-older");
        let moved_current = directory.path().join("saved-current");
        let older_mark = write(&older, b"old-a\nold-b\n");
        std::fs::write(&current, b"current-a\ncurrent-b\n").expect("write current fixture");
        let mut saved = entry(&current, 4, 20);
        saved.older_files = vec![older_mark];
        std::fs::rename(&older, &moved_older).expect("move saved older fixture");
        std::fs::rename(&current, &moved_current).expect("move saved current fixture");
        std::fs::write(&older, b"new-a\nnew-b\n").expect("replace older fixture");
        std::fs::write(&current, b"newer-a\nnewer-b\n").expect("replace current fixture");

        assert_eq!(
            deleted_prefix_records(&saved, &[older, current], &[]),
            saved.position
        );
    }

    #[test]
    fn deleted_prefix_finds_the_last_read_log_after_it_was_compressed_or_copied() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let older = directory.path().join("access.log.1");
        let current = directory.path().join("access.log");
        let compressed = directory.path().join("access.log.1.gz");
        let older_mark = write(&older, b"a1\na2\na3\n");
        std::fs::write(&current, b"t1\nt2\n").expect("write current fixture");
        let mut saved = entry(&current, 5, 6);
        saved.older_files = vec![older_mark];

        // rotate 1 + compress without delaycompress: the read rotation is deleted, the read
        // current log becomes a new compressed file, and nginx starts a new current log.
        std::fs::remove_file(&older).expect("delete read rotation");
        write_gzip(&compressed, b"t1\nt2\nu1\nu2\n");
        std::fs::remove_file(&current).expect("rename current fixture");
        std::fs::write(&current, b"n1\nn2\n").expect("write new current fixture");
        assert_eq!(
            deleted_prefix_records(&saved, &[compressed.clone(), current.clone()], &[]),
            3
        );
        // Without the compressed log nothing shows where the importer stopped.
        assert_eq!(deleted_prefix_records(&saved, &[current.clone()], &[]), 5);

        // copytruncate + rotate 1: the read rotation is replaced by a copy, and the current log
        // keeps its identity but is cut below the saved offset.
        let copytruncate = tempfile::tempdir().expect("create copytruncate fixture");
        let older = copytruncate.path().join("access.log.1");
        let current = copytruncate.path().join("access.log");
        let older_mark = write(&older, b"a1\na2\na3\na4\n");
        std::fs::write(&current, b"t1\nt2\n").expect("write current fixture");
        let mut saved = entry(&current, 6, 6);
        saved.older_files = vec![older_mark];
        std::fs::remove_file(&older).expect("delete read rotation");
        std::fs::write(&older, b"t1\nt2\nu1\n").expect("write copied rotation");
        std::fs::write(&current, b"n1\n").expect("truncate current fixture");
        assert_eq!(deleted_prefix_records(&saved, &[older, current], &[]), 4);
    }

    #[test]
    fn identity_collision_does_not_establish_a_changed_mark() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let missing = directory.path().join("missing.log");
        let replacement = directory.path().join("access.log.1");
        let current = directory.path().join("access.log");
        let moved_current = directory.path().join("saved-current");
        let mut collision = write(&missing, b"old\n");
        std::fs::write(&current, b"current\n").expect("write current fixture");
        let mut saved = entry(&current, 2, 8);
        std::fs::rename(&current, &moved_current).expect("move saved current fixture");
        std::fs::write(&replacement, b"different-length\n").expect("write collision fixture");
        std::fs::write(&current, b"new-current\n").expect("replace current fixture");
        collision.identity = file_identity(&replacement).expect("read collision identity");
        saved.older_files = vec![collision.clone()];

        assert_eq!(
            deleted_prefix_records(&saved, &[replacement.clone(), current], &[]),
            saved.position
        );
        assert_eq!(
            mark_records(
                &saved,
                &replacement,
                &collision.identity,
                std::fs::metadata(&replacement)
                    .expect("read collision length")
                    .len(),
                false,
            ),
            None
        );
    }

    #[test]
    fn appended_plain_mark_requires_its_saved_prefix() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let older = directory.path().join("access.log.1");
        let current = directory.path().join("access.log");
        let mut older_mark = write(&older, b"old-a\nold-b\n");
        older_mark.offset = Some(12);
        older_mark.tail_crc = Some(tail_crc(&older, 12).expect("hash older prefix"));
        std::fs::write(&current, b"current\n").expect("write current fixture");
        let mut saved = entry(&current, 3, 8);
        saved.older_files = vec![older_mark.clone()];
        std::fs::write(&older, b"old-a\nold-b\nlate\n").expect("append older fixture");

        assert_eq!(
            deleted_prefix_records(&saved, &[older.clone(), current], &[]),
            0
        );
        std::fs::write(&older, b"changed-prefix\nlate\n").expect("rewrite older fixture");
        assert_eq!(
            deleted_prefix_records(&saved, &[older], &[]),
            saved.position
        );
    }

    #[test]
    fn a_new_log_with_a_deleted_logs_number_and_length_is_not_that_log() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let older = directory.path().join("access.log.1");
        let recycled = directory.path().join("access.log.2");
        let unchanged = directory.path().join("access.log.3");
        let current = directory.path().join("access.log");
        let moved_current = directory.path().join("saved-current");
        let mut older_mark = write(&older, b"a1\na2\na3\n");
        older_mark.offset = Some(older_mark.len);
        older_mark.tail_crc = Some(tail_crc(&older, older_mark.len).expect("hash older log"));
        std::fs::write(&current, b"t1\nt2\n").expect("write current fixture");
        let mut saved = entry(&current, 5, 6);
        std::fs::write(&recycled, b"b1\nb2\nb3\n").expect("write recycled fixture");
        std::fs::write(&unchanged, b"a1\na2\na3\n").expect("write unchanged fixture");

        // The file system gave the deleted older log's number to a different log of the same length.
        let mut recycled_mark = older_mark.clone();
        recycled_mark.identity = file_identity(&recycled).expect("read recycled identity");
        saved.older_files = vec![recycled_mark];

        // The saved current log survives beside it, so it is the older record count that proves the
        // position, not zero.
        let with_current = [recycled.clone(), current.clone()];
        assert_eq!(
            proven_deleted_records(&saved, &with_current, &[]),
            Some(older_mark.records)
        );
        assert!(resume_point(&saved, 5, &with_current, &[]).is_none());

        // No other log proves where the importer stopped, so the whole position counts.
        std::fs::rename(&current, &moved_current).expect("move saved current fixture");
        assert_eq!(
            proven_deleted_records(&saved, std::slice::from_ref(&recycled), &[]),
            None
        );
        assert_eq!(
            deleted_prefix_records(&saved, &[recycled], &[]),
            saved.position
        );

        // The same number and the same bytes is the log the record names. The last read log is gone,
        // so its records are.
        let mut unchanged_mark = older_mark.clone();
        unchanged_mark.identity = file_identity(&unchanged).expect("read unchanged identity");
        saved.older_files = vec![unchanged_mark];
        assert_eq!(
            proven_deleted_records(&saved, &[unchanged], &[]),
            Some(saved.file_records)
        );
    }

    #[test]
    fn a_mark_with_a_hash_credits_only_the_bytes_it_hashed() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let older = directory.path().join("access.log.1");
        let other = directory.path().join("access.log.2");
        let compressed = directory.path().join("access.log.3.gz");
        let unreadable = directory.path().join("access.log.4");
        let current = directory.path().join("access.log");
        let mut older_mark = write(&older, b"a1\na2\na3\n");
        older_mark.offset = Some(older_mark.len);
        older_mark.tail_crc = Some(tail_crc(&older, older_mark.len).expect("hash older log"));
        std::fs::write(&current, b"t1\nt2\n").expect("write current fixture");
        let mut saved = entry(&current, 5, 6);
        saved.older_files = vec![older_mark.clone()];
        std::fs::write(&other, b"b1\nb2\nb3\n").expect("write other fixture");
        std::fs::write(&compressed, b"b1\nb2\nb3\n").expect("write compressed fixture");
        // A directory cannot be read as a log on any platform, with no permission change.
        std::fs::create_dir(&unreadable).expect("create unreadable fixture");
        let identity = &older_mark.identity;
        let len = older_mark.len;

        assert_eq!(
            mark_records(&saved, &older, identity, len, false),
            Some(older_mark.records)
        );
        // A different log that took the deleted log's number, plain or compressed, is not that log.
        assert_eq!(mark_records(&saved, &other, identity, len, false), None);
        assert_eq!(
            mark_records(&saved, &compressed, identity, len, false),
            None
        );
        // A member that cannot be read gives no evidence against the mark, so it keeps its credit.
        assert_eq!(
            mark_records(&saved, &unreadable, identity, len, false),
            Some(older_mark.records)
        );
    }

    #[test]
    fn an_unreadable_hash_is_not_proof_of_a_saved_log() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let newer = directory.path().join("access.log.1");
        let current = directory.path().join("access.log");
        let mut mark = write(&newer, b"a1\na2\na3\n");
        // An offset past the end of the file makes the hash read fail on every platform, with no
        // permission change.
        mark.offset = Some(mark.len + 1);
        mark.tail_crc = Some(0);
        assert!(tail_crc(&newer, mark.offset.expect("mark offset")).is_err());
        std::fs::write(&current, b"t1\nt2\n").expect("write current fixture");
        let mut saved = entry(&current, 5, 6);
        saved.older_files = vec![mark.clone()];

        // The log has the saved log's number and length but its hash cannot be read, so it is not
        // shown to be that log.
        assert!(!mark_matches(&mark, &newer, &mark.identity, mark.len));
        let with_current = [newer.clone(), current.clone()];
        assert!(resume_point(&saved, 5, &with_current, &[]).is_none());
        assert_eq!(
            proven_deleted_records(&saved, &with_current, &[]),
            Some(mark.records)
        );

        // With no other log to prove where the importer stopped, the whole position counts.
        assert_eq!(proven_deleted_records(&saved, &[newer.clone()], &[]), None);
        assert_eq!(
            deleted_prefix_records(&saved, &[newer.clone()], &[]),
            saved.position
        );

        // A log that failed to open keeps the credit the earlier pass gave it.
        assert_eq!(
            mark_records(&saved, &newer, &mark.identity, mark.len, false),
            Some(mark.records)
        );
    }

    #[test]
    fn entry_after_run_keeps_only_the_valid_frozen_entry() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let path = directory.path().join("access.log");
        std::fs::write(&path, b"one\ntwo\n").expect("write resume fixture");
        let previous = entry(&path, 2, 8);
        let fresh = StemResume {
            position: 3,
            ..previous.clone()
        };

        assert_eq!(
            entry_after_run(Some(&previous), Some(fresh.clone()), false, 3, 2),
            Some(fresh.clone())
        );
        assert_eq!(
            entry_after_run(Some(&previous), None, true, 2, 2),
            Some(previous.clone())
        );
        assert_eq!(entry_after_run(None, None, true, 2, 2), None);
        // The pass stopped at a newer log, and the entry names the last one it read.
        assert_eq!(
            entry_after_run(Some(&previous), Some(fresh.clone()), true, 3, 2),
            Some(fresh)
        );
    }

    #[test]
    fn load_defaults_and_save_sets_the_schema_version() {
        let directory = tempfile::tempdir().expect("create resume fixture");
        let path = directory.path().join("resume.json");
        assert_eq!(load(&path), ResumeFile::default());
        std::fs::write(&path, "not json").expect("write malformed sidecar");
        assert_eq!(load(&path), ResumeFile::default());
        std::fs::write(&path, r#"{"schema_version":9,"stems":{}}"#)
            .expect("write unsupported sidecar");
        assert_eq!(load(&path), ResumeFile::default());

        save(&path, &ResumeFile::default()).expect("save resume sidecar");
        assert_eq!(load(&path).schema_version, RESUME_SCHEMA_VERSION);

        let old_mark: FileMark =
            serde_json::from_str(r#"{"identity":{"first":1,"second":2},"len":3,"records":4}"#)
                .expect("load old schema mark");
        assert_eq!(old_mark.offset, None);
        assert_eq!(old_mark.tail_crc, None);
        assert!(!old_mark.may_hold_unread);
        let written = serde_json::to_string(&old_mark).expect("write mark");
        assert!(!written.contains("may_hold_unread"), "{written}");
    }
}
