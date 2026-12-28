// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A preloaded library that refuses to open the file named by `LANCACHE_TEST_DENY_PATH` (EACCES) or
//! `LANCACHE_TEST_OPEN_ERROR_PATH` (EIO), shared by the tests of a log file the app may not read. It can
//! also rotate logs under a running program: the first time the file named by
//! `LANCACHE_TEST_RENAME_AFTER_READ` was read to its end, it does the renames in `LANCACHE_TEST_RENAMES`, a
//! list of old and new paths with one path on each line. It does the same renames the first time a file
//! was renamed onto the path in `LANCACHE_TEST_RENAME_AFTER_REPLACE`. The status of the file named by
//! `LANCACHE_TEST_STATUS_ERROR_PATH` cannot be read (EIO) and the status of the file named by
//! `LANCACHE_TEST_STATUS_REFUSED_PATH` is refused (EACCES), as on a network share that fails for one file,
//! while its folder still lists it. `LANCACHE_TEST_LISTED_NUMBERS` rewrites the file numbers returned by
//! `readdir64`: `same` gives every entry one number, and any other value shifts every entry's number.
//! After `LANCACHE_TEST_TARGET_PATH` reaches EOF on read, the next `statx` on that path fails with EIO when
//! `LANCACHE_TEST_FAIL_STATUS` is set or renames `LANCACHE_TEST_REPLACE_WITH` onto it right after the real
//! `statx` succeeds.
//! It can also fail one stage of creating a cache repair receipt inside `LANCACHE_TEST_RECEIPT_DIR`
//! when `LANCACHE_TEST_RECEIPT_STAGE` is `create`, `write`, `sync`, or `dir_sync`, using
//! `LANCACHE_TEST_RECEIPT_ERRNO` (`ENOSPC`, `EDQUOT`, or `EACCES`), and creates
//! `LANCACHE_TEST_RECEIPT_HIT_FILE` when that injected failure fires.

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

pub fn compile_open_deny_shim(dir: &Path) -> PathBuf {
    let source = dir.join("deny_open.c");
    let library = dir.join("deny_open.so");
    fs::write(
        &source,
        r#"
#define _GNU_SOURCE
#include <dlfcn.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

static int fail_open_errno(const char *path) {
    const char *deny = getenv("LANCACHE_TEST_DENY_PATH");
    if (deny != NULL && path != NULL && strcmp(path, deny) == 0) {
        return EACCES;
    }
    const char *io_error = getenv("LANCACHE_TEST_OPEN_ERROR_PATH");
    if (io_error != NULL && path != NULL && strcmp(path, io_error) == 0) {
        return EIO;
    }
    return 0;
}

struct dirent64 *readdir64(DIR *folder) {
    struct dirent64 *(*next)(DIR *) = dlsym(RTLD_NEXT, "readdir64");
    struct dirent64 *entry = next(folder);
    const char *mode = getenv("LANCACHE_TEST_LISTED_NUMBERS");
    if (entry != NULL && mode != NULL) {
        entry->d_ino = strcmp(mode, "same") == 0 ? 0xffffffffUL : entry->d_ino + 1000000007UL;
    }
    return entry;
}

static int read_eof;
static int triggered;

static int matches_path(int dirfd, const char *path, const char *env_name) {
    const char *target = getenv(env_name);
    char folder_link[64];
    char full[PATH_MAX];
    if (target == NULL || path == NULL || *path == '\0') {
        return 0;
    }
    if (*path == '/' || dirfd == AT_FDCWD) {
        return strcmp(path, target) == 0;
    }
    snprintf(folder_link, sizeof(folder_link), "/proc/self/fd/%d", dirfd);
    ssize_t length = readlink(folder_link, full, sizeof(full) - 1);
    if (length < 0) {
        return 0;
    }
    snprintf(full + length, sizeof(full) - length, "/%s", path);
    return strcmp(full, target) == 0;
}

int statx(int dirfd, const char *pathname, int flags, unsigned int mask, struct statx *buf) {
    // The Rust library calls this with a null path to learn whether statx exists, and the header lets the
    // compiler drop a null check on the parameter itself.
    const char *volatile path = pathname;
    if (matches_path(dirfd, path, "LANCACHE_TEST_STATUS_ERROR_PATH")) {
        errno = EIO;
        return -1;
    }
    if (matches_path(dirfd, path, "LANCACHE_TEST_STATUS_REFUSED_PATH")) {
        errno = EACCES;
        return -1;
    }
    int (*next)(int, const char *, int, unsigned int, struct statx *) = dlsym(RTLD_NEXT, "statx");
    if (read_eof && matches_path(dirfd, path, "LANCACHE_TEST_TARGET_PATH") &&
        !__sync_lock_test_and_set(&triggered, 1)) {
        if (getenv("LANCACHE_TEST_FAIL_STATUS") != NULL) {
            errno = EIO;
            return -1;
        }
        int result = next(dirfd, pathname, flags, mask, buf);
        const char *replacement = getenv("LANCACHE_TEST_REPLACE_WITH");
        const char *target = getenv("LANCACHE_TEST_TARGET_PATH");
        if (result == 0 && replacement != NULL && target != NULL) {
            if (rename(replacement, target) != 0) {
                perror("rename replacement");
                abort();
            }
        }
        return result;
    }
    return next(dirfd, pathname, flags, mask, buf);
}

static void do_renames(void) {
    char *paths = strdup(getenv("LANCACHE_TEST_RENAMES"));
    char *rest = paths;
    char *from;
    while ((from = strsep(&rest, "\n")) != NULL && rest != NULL) {
        if (rename(from, strsep(&rest, "\n")) != 0) {
            perror(from);
            abort();
        }
    }
    free(paths);
}

static void rename_after_read(int fd) {
    static int renamed;
    const char *path = getenv("LANCACHE_TEST_RENAME_AFTER_READ");
    struct stat named, opened;
    if (path == NULL || stat(path, &named) != 0 || fstat(fd, &opened) != 0 ||
        named.st_dev != opened.st_dev || named.st_ino != opened.st_ino ||
        __sync_lock_test_and_set(&renamed, 1)) {
        return;
    }
    do_renames();
}

static __thread int in_receipt_hook;

static int receipt_error_code(void) {
    const char *name = getenv("LANCACHE_TEST_RECEIPT_ERRNO");
    if (name == NULL) {
        return 0;
    }
    if (strcmp(name, "ENOSPC") == 0) {
        return ENOSPC;
    }
    if (strcmp(name, "EDQUOT") == 0) {
        return EDQUOT;
    }
    if (strcmp(name, "EACCES") == 0) {
        return EACCES;
    }
    return 0;
}

static void record_receipt_hit(void) {
    const char *hit_file = getenv("LANCACHE_TEST_RECEIPT_HIT_FILE");
    if (hit_file == NULL || *hit_file == '\0') {
        return;
    }
    int (*raw_open)(const char *, int, ...) = dlsym(RTLD_NEXT, "open");
    int fd = raw_open(hit_file, O_CREAT | O_WRONLY | O_TRUNC, 0644);
    if (fd >= 0) {
        close(fd);
    }
}

static int resolve_path(int dirfd, const char *path, char *out, size_t out_size) {
    if (path == NULL || *path == '\0') {
        return 0;
    }
    if (*path == '/' || dirfd == AT_FDCWD) {
        int written = snprintf(out, out_size, "%s", path);
        return written > 0 && (size_t)written < out_size;
    }
    char folder_link[64];
    char folder[PATH_MAX];
    snprintf(folder_link, sizeof(folder_link), "/proc/self/fd/%d", dirfd);
    ssize_t length = readlink(folder_link, folder, sizeof(folder) - 1);
    if (length < 0) {
        return 0;
    }
    folder[length] = '\0';
    int written = snprintf(out, out_size, "%s/%s", folder, path);
    return written > 0 && (size_t)written < out_size;
}

static int has_suffix(const char *value, const char *suffix) {
    size_t value_len = strlen(value);
    size_t suffix_len = strlen(suffix);
    return value_len >= suffix_len && strcmp(value + value_len - suffix_len, suffix) == 0;
}

static int matches_receipt_prefix(const char *full, const char *dir) {
    const char *prefix = "/.lancache-repair-";
    size_t dir_len = strlen(dir);
    return strncmp(full, dir, dir_len) == 0 &&
           strncmp(full + dir_len, prefix, strlen(prefix)) == 0;
}

static int fd_path(int fd, char *out, size_t out_size) {
    if (fd <= 2) {
        return 0;
    }
    char link_path[64];
    snprintf(link_path, sizeof(link_path), "/proc/self/fd/%d", fd);
    ssize_t length = readlink(link_path, out, out_size - 1);
    if (length < 0) {
        return 0;
    }
    out[length] = '\0';
    return 1;
}

static int receipt_stage_errno(const char *wanted_stage) {
    const char *stage = getenv("LANCACHE_TEST_RECEIPT_STAGE");
    const char *dir = getenv("LANCACHE_TEST_RECEIPT_DIR");
    if (stage == NULL || dir == NULL || *dir == '\0' || strcmp(stage, wanted_stage) != 0) {
        return 0;
    }
    return receipt_error_code();
}

static int receipt_open_errno(int dirfd, const char *pathname) {
    if (in_receipt_hook) {
        return 0;
    }
    int err = receipt_stage_errno("create");
    if (err == 0) {
        return 0;
    }
    in_receipt_hook = 1;
    char full[PATH_MAX];
    int hit = resolve_path(dirfd, pathname, full, sizeof(full)) &&
              matches_receipt_prefix(full, getenv("LANCACHE_TEST_RECEIPT_DIR")) &&
              has_suffix(full, ".tmp");
    if (hit) {
        record_receipt_hit();
    }
    in_receipt_hook = 0;
    return hit ? err : 0;
}

static int receipt_sync_errno(int fd) {
    if (in_receipt_hook) {
        return 0;
    }
    int file_err = receipt_stage_errno("sync");
    int dir_err = receipt_stage_errno("dir_sync");
    if (file_err == 0 && dir_err == 0) {
        return 0;
    }
    in_receipt_hook = 1;
    char full[PATH_MAX];
    const char *dir = getenv("LANCACHE_TEST_RECEIPT_DIR");
    int err = 0;
    if (fd_path(fd, full, sizeof(full))) {
        if (file_err != 0 && matches_receipt_prefix(full, dir)) {
            err = file_err;
            record_receipt_hit();
        } else if (dir_err != 0 && strcmp(full, dir) == 0) {
            err = dir_err;
            record_receipt_hit();
        }
    }
    in_receipt_hook = 0;
    return err;
}

ssize_t write(int fd, const void *buf, size_t count) {
    ssize_t (*next)(int, const void *, size_t) = dlsym(RTLD_NEXT, "write");
    if (!in_receipt_hook) {
        int err = receipt_stage_errno("write");
        if (err != 0) {
            in_receipt_hook = 1;
            char full[PATH_MAX];
            int hit = fd_path(fd, full, sizeof(full)) &&
                      matches_receipt_prefix(full, getenv("LANCACHE_TEST_RECEIPT_DIR"));
            if (hit) {
                record_receipt_hit();
            }
            in_receipt_hook = 0;
            if (hit) {
                errno = err;
                return -1;
            }
        }
    }
    return next(fd, buf, count);
}

int fsync(int fd) {
    int (*next)(int) = dlsym(RTLD_NEXT, "fsync");
    int err = receipt_sync_errno(fd);
    if (err != 0) {
        errno = err;
        return -1;
    }
    return next(fd);
}

int fdatasync(int fd) {
    int (*next)(int) = dlsym(RTLD_NEXT, "fdatasync");
    int err = receipt_sync_errno(fd);
    if (err != 0) {
        errno = err;
        return -1;
    }
    return next(fd);
}

int rename(const char *from, const char *to) {
    static int renamed;
    const char *path = getenv("LANCACHE_TEST_RENAME_AFTER_REPLACE");
    int (*next)(const char *, const char *) = dlsym(RTLD_NEXT, "rename");
    int result = next(from, to);
    if (result == 0 && path != NULL && strcmp(to, path) == 0 &&
        !__sync_lock_test_and_set(&renamed, 1)) {
        do_renames();
    }
    return result;
}

static void mark_target_eof(int fd) {
    const char *target = getenv("LANCACHE_TEST_TARGET_PATH");
    struct stat named, opened;
    if (!read_eof && target != NULL && stat(target, &named) == 0 && fstat(fd, &opened) == 0 &&
        named.st_dev == opened.st_dev && named.st_ino == opened.st_ino) {
        read_eof = 1;
    }
}

ssize_t read(int fd, void *buf, size_t count) {
    ssize_t (*next)(int, void *, size_t) = dlsym(RTLD_NEXT, "read");
    ssize_t bytes = next(fd, buf, count);
    if (bytes == 0 && count > 0) {
        rename_after_read(fd);
        mark_target_eof(fd);
    }
    return bytes;
}

int open(const char *pathname, int flags, ...) {
    int open_errno = fail_open_errno(pathname);
    if (open_errno == 0) {
        open_errno = receipt_open_errno(AT_FDCWD, pathname);
    }
    if (open_errno != 0) {
        errno = open_errno;
        return -1;
    }
    int (*next)(const char *, int, ...) = dlsym(RTLD_NEXT, "open");
    if (flags & O_CREAT) {
        va_list ap;
        va_start(ap, flags);
        mode_t mode = va_arg(ap, mode_t);
        va_end(ap);
        return next(pathname, flags, mode);
    }
    return next(pathname, flags);
}

int open64(const char *pathname, int flags, ...) {
    int open_errno = fail_open_errno(pathname);
    if (open_errno == 0) {
        open_errno = receipt_open_errno(AT_FDCWD, pathname);
    }
    if (open_errno != 0) {
        errno = open_errno;
        return -1;
    }
    int (*next)(const char *, int, ...) = dlsym(RTLD_NEXT, "open64");
    if (flags & O_CREAT) {
        va_list ap;
        va_start(ap, flags);
        mode_t mode = va_arg(ap, mode_t);
        va_end(ap);
        return next(pathname, flags, mode);
    }
    return next(pathname, flags);
}

int openat(int dirfd, const char *pathname, int flags, ...) {
    int open_errno = fail_open_errno(pathname);
    if (open_errno == 0) {
        open_errno = receipt_open_errno(dirfd, pathname);
    }
    if (open_errno != 0) {
        errno = open_errno;
        return -1;
    }
    int (*next)(int, const char *, int, ...) = dlsym(RTLD_NEXT, "openat");
    if (flags & O_CREAT) {
        va_list ap;
        va_start(ap, flags);
        mode_t mode = va_arg(ap, mode_t);
        va_end(ap);
        return next(dirfd, pathname, flags, mode);
    }
    return next(dirfd, pathname, flags);
}

int openat64(int dirfd, const char *pathname, int flags, ...) {
    int open_errno = fail_open_errno(pathname);
    if (open_errno == 0) {
        open_errno = receipt_open_errno(dirfd, pathname);
    }
    if (open_errno != 0) {
        errno = open_errno;
        return -1;
    }
    int (*next)(int, const char *, int, ...) = dlsym(RTLD_NEXT, "openat64");
    if (flags & O_CREAT) {
        va_list ap;
        va_start(ap, flags);
        mode_t mode = va_arg(ap, mode_t);
        va_end(ap);
        return next(dirfd, pathname, flags, mode);
    }
    return next(dirfd, pathname, flags);
}
"#,
    )
    .unwrap();

    let status = Command::new("cc")
        .args(["-shared", "-fPIC", "-O2", "-o"])
        .arg(&library)
        .arg(&source)
        .arg("-ldl")
        .status()
        .expect("compile LD_PRELOAD shim with cc");
    assert!(status.success(), "cc failed to compile open-deny shim");
    library
}
