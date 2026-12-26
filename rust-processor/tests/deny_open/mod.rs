//! A preloaded library that refuses to open the file named by `LANCACHE_TEST_DENY_PATH`, shared by the
//! tests of a log file the app may not read. It can also rotate logs under a running program: the first
//! time the file named by `LANCACHE_TEST_RENAME_AFTER_READ` was read to its end, it does the renames in
//! `LANCACHE_TEST_RENAMES`, a list of old and new paths with one path on each line. It does the same renames
//! the first time a file was renamed onto the path in `LANCACHE_TEST_RENAME_AFTER_REPLACE`. The status of the file
//! named by `LANCACHE_TEST_STATUS_ERROR_PATH` cannot be read (EIO), as on a network share that fails for one
//! file, while its folder still lists it.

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
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

static int should_deny(const char *path) {
    const char *deny = getenv("LANCACHE_TEST_DENY_PATH");
    return deny != NULL && path != NULL && strcmp(path, deny) == 0;
}

static int status_fails(int dirfd, const char *path) {
    const char *failing = getenv("LANCACHE_TEST_STATUS_ERROR_PATH");
    char folder_link[64];
    char full[PATH_MAX];
    if (failing == NULL || path == NULL || *path == '\0') {
        return 0;
    }
    if (*path == '/' || dirfd == AT_FDCWD) {
        return strcmp(path, failing) == 0;
    }
    snprintf(folder_link, sizeof(folder_link), "/proc/self/fd/%d", dirfd);
    ssize_t length = readlink(folder_link, full, sizeof(full) - 1);
    if (length < 0) {
        return 0;
    }
    snprintf(full + length, sizeof(full) - length, "/%s", path);
    return strcmp(full, failing) == 0;
}

int statx(int dirfd, const char *pathname, int flags, unsigned int mask, struct statx *buf) {
    // The Rust library calls this with a null path to learn whether statx exists, and the header lets the
    // compiler drop a null check on the parameter itself.
    const char *volatile path = pathname;
    if (status_fails(dirfd, path)) {
        errno = EIO;
        return -1;
    }
    int (*next)(int, const char *, int, unsigned int, struct statx *) = dlsym(RTLD_NEXT, "statx");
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

ssize_t read(int fd, void *buf, size_t count) {
    ssize_t (*next)(int, void *, size_t) = dlsym(RTLD_NEXT, "read");
    ssize_t bytes = next(fd, buf, count);
    if (bytes == 0 && count > 0) {
        rename_after_read(fd);
    }
    return bytes;
}

int open(const char *pathname, int flags, ...) {
    if (should_deny(pathname)) {
        errno = EACCES;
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
    if (should_deny(pathname)) {
        errno = EACCES;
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
    if (should_deny(pathname)) {
        errno = EACCES;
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
    if (should_deny(pathname)) {
        errno = EACCES;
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
