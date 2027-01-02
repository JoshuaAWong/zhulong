use crate::{
    notice::Notice,
    sources::{handle, signal},
};
use serde::Deserialize;
use std::{
    collections::VecDeque,
    ffi::OsString,
    fs::File,
    io::{self, Read, Seek, SeekFrom},
    os::windows::{
        ffi::{OsStrExt, OsStringExt},
        io::{AsRawHandle, OwnedHandle},
    },
    path::{Component, Path, PathBuf},
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::SYSTEMTIME,
    Storage::FileSystem::*,
    System::{
        IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED},
        SystemInformation::GetSystemTime,
    },
};

#[derive(Deserialize)]
struct Record<'a> {
    timestamp: &'a str,
    r#type: &'a str,
    #[serde(borrow)]
    payload: Payload<'a>,
}

#[derive(Deserialize)]
struct Payload<'a> {
    r#type: &'a str,
    name: Option<&'a str>,
    error: Option<serde::de::IgnoredAny>,
}

// 只解析状态字段。内容、工具参数、回答不构造为字符串或写入日志。
fn parse(line: &[u8], start: &str) -> Option<Notice> {
    let record: Record = serde_json::from_slice(line).ok()?;
    let stamp = record.timestamp;
    if stamp.len() != 24 || !stamp.ends_with('Z') || stamp < start {
        return None;
    }
    match (record.r#type, record.payload.r#type) {
        ("event_msg", "task_started") => Some(Notice::Started),
        ("event_msg", "task_complete") if record.payload.error.is_some() => Some(Notice::Failed),
        ("event_msg", "task_complete") => Some(Notice::Done),
        ("event_msg", "turn_aborted") => Some(Notice::Aborted),
        ("event_msg", "task_failed") => Some(Notice::Failed),
        ("response_item", "function_call")
            if matches!(
                record.payload.name,
                Some(
                    "request_user_input"
                        | "request_user_input_async"
                        | "functions.request_user_input_async"
                )
            ) =>
        {
            Some(Notice::Waiting)
        }
        _ => None,
    }
}

fn now_utc() -> String {
    let mut t = SYSTEMTIME::default();
    unsafe {
        GetSystemTime(&mut t);
    }
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:03}Z",
        t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds
    )
}

struct Tails {
    start: String,
    positions: VecDeque<(PathBuf, u64)>,
}

impl Tails {
    fn read(&mut self, path: PathBuf, notify: &mut impl FnMut(Notice)) -> io::Result<()> {
        let mut file = File::open(&path)?;
        let len = file.metadata()?.len();
        let last = self
            .positions
            .iter()
            .find(|(name, _)| name == &path)
            .map_or(0, |(_, pos)| *pos);
        let start = if last > len { 0 } else { last };
        // 首次看到正在写入的旧文件或突发追加时仅取末尾，跨界残行不能当成一条新记录。
        let offset = start.max(len.saturating_sub(256 * 1024));
        if offset == len && len != 0 {
            return Ok(());
        }
        file.seek(SeekFrom::Start(offset))?;
        let mut data = Vec::new();
        file.take(len - offset).read_to_end(&mut data)?;
        let mut pos = offset;
        for line in data.split_inclusive(|b| *b == b'\n') {
            if !line.ends_with(b"\n") {
                break;
            }
            if (offset == start || pos != offset)
                && let Some(kind) = parse(line, &self.start)
            {
                notify(kind);
            }
            pos += line.len() as u64;
        }
        self.positions.retain(|(name, _)| name != &path);
        self.positions.push_front((path, pos));
        self.positions.truncate(128);
        Ok(())
    }
}

pub struct Watch {
    dir: OwnedHandle,
    root: PathBuf,
    pub ready: OwnedHandle,
    // Windows 异步写入期间，缓冲区与 OVERLAPPED 的地址必须不变。
    op: Box<OVERLAPPED>,
    buf: Box<[u32]>,
    tails: Tails,
}

impl Watch {
    pub fn new() -> io::Result<Self> {
        let home = std::env::var_os("CODEX_HOME")
            .map(PathBuf::from)
            .or_else(|| std::env::var_os("USERPROFILE").map(|p| PathBuf::from(p).join(".codex")))
            .ok_or_else(|| io::Error::other("缺少 Codex 目录"))?;
        Self::open(&home.join("sessions"))
    }

    fn open(root: &Path) -> io::Result<Self> {
        let root = root.canonicalize()?;
        let path: Vec<_> = root.as_os_str().encode_wide().chain([0]).collect();
        let dir = handle(unsafe {
            CreateFileW(
                path.as_ptr(),
                FILE_LIST_DIRECTORY,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                null(),
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED,
                null_mut(),
            )
        })?;
        let ready = signal()?;
        let mut watch = Self {
            dir,
            root,
            ready,
            op: Box::default(),
            buf: vec![0; 8192].into_boxed_slice(),
            tails: Tails {
                start: now_utc(),
                positions: VecDeque::new(),
            },
        };
        watch.arm()?;
        Ok(watch)
    }

    fn arm(&mut self) -> io::Result<()> {
        *self.op = OVERLAPPED {
            hEvent: self.ready.as_raw_handle(),
            ..Default::default()
        };
        let ok = unsafe {
            ReadDirectoryChangesW(
                self.dir.as_raw_handle(),
                self.buf.as_mut_ptr().cast(),
                size_of_val(&*self.buf) as u32,
                1,
                FILE_NOTIFY_CHANGE_FILE_NAME
                    | FILE_NOTIFY_CHANGE_LAST_WRITE
                    | FILE_NOTIFY_CHANGE_SIZE,
                null_mut(),
                &mut *self.op,
                None,
            )
        };
        if ok == 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(())
    }

    pub fn take(&mut self, mut notify: impl FnMut(Notice)) -> io::Result<()> {
        let mut bytes = 0;
        if unsafe { GetOverlappedResult(self.dir.as_raw_handle(), &*self.op, &mut bytes, 0) } == 0 {
            return Err(io::Error::last_os_error());
        }
        let mut paths = vec![];
        let mut offset = 0;
        while offset + 12 <= bytes as usize {
            let header = &self.buf[offset / 4..];
            let (next, action, len) = (header[0] as usize, header[1], header[2] as usize);
            if len % 2 != 0 || offset + 12 + len > bytes as usize {
                break;
            }
            if matches!(
                action,
                FILE_ACTION_MODIFIED | FILE_ACTION_ADDED | FILE_ACTION_RENAMED_NEW_NAME
            ) {
                let name = unsafe {
                    std::slice::from_raw_parts(header.as_ptr().add(3).cast::<u16>(), len / 2)
                };
                let path = PathBuf::from(OsString::from_wide(name));
                if rollout(&path) && !paths.contains(&path) {
                    paths.push(path);
                }
            }
            if next < 12 || next % 4 != 0 {
                break;
            }
            offset += next;
        }
        self.arm()?;
        if bytes == 0 {
            eprintln!("Codex 文件变更缓冲已满，本批状态未知");
        }
        for name in paths {
            if let Ok(path) = self.root.join(name).canonicalize()
                && path.starts_with(&self.root)
                && rollout(&path)
                && let Err(err) = self.tails.read(path, &mut notify)
            {
                eprintln!("Codex 新记录不可读：{}", err.kind());
            }
        }
        Ok(())
    }
}

fn rollout(path: &Path) -> bool {
    !path
        .components()
        .any(|part| matches!(part, Component::ParentDir))
        && path
            .file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.starts_with("rollout-") && n.ends_with(".jsonl"))
}

impl Drop for Watch {
    fn drop(&mut self) {
        // 取消只发请求，等待结束才能回收系统仍可能使用的内存。
        unsafe {
            let mut bytes = 0;
            CancelIoEx(self.dir.as_raw_handle(), &*self.op);
            GetOverlappedResult(self.dir.as_raw_handle(), &*self.op, &mut bytes, 1);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn status_only() {
        let now = now_utc();
        let event = |kind: &str, error: bool| {
            let error = if error {
                r#"{"message":"ignore"}"#
            } else {
                "null"
            };
            format!(
                r#"{{"timestamp":"{now}","type":"event_msg","payload":{{"type":"{kind}","error":{error}}}}}"#
            )
        };
        assert_eq!(
            parse(event("task_started", false).as_bytes(), &now),
            Some(Notice::Started)
        );
        assert_eq!(
            parse(event("task_complete", true).as_bytes(), &now),
            Some(Notice::Failed)
        );
        assert_eq!(
            parse(event("task_complete", false).as_bytes(), &now),
            Some(Notice::Done)
        );
        assert_eq!(
            parse(event("turn_aborted", false).as_bytes(), &now),
            Some(Notice::Aborted)
        );
        assert!(parse(event("user_message", false).as_bytes(), &now).is_none());
        assert!(!rollout(Path::new("../rollout-a.jsonl")));
    }

    #[test]
    fn directory_notifications_skip_history_and_join_fragments() {
        use std::{fs, io::Write, time::Duration};
        use windows_sys::Win32::{
            Foundation::WAIT_OBJECT_0, System::Threading::WaitForSingleObject,
        };
        let root = std::env::temp_dir().join(format!(
            "zhulong-events-{}-{}",
            std::process::id(),
            now_utc().replace(':', "")
        ));
        fs::create_dir(&root).unwrap();
        let file = root.join("rollout-test.jsonl");
        let old = format!(
            r#"{{"timestamp":"{}","type":"event_msg","payload":{{"type":"task_started"}}}}"#,
            now_utc()
        );
        fs::write(&file, format!("{old}\n")).unwrap();
        std::thread::sleep(Duration::from_millis(30));
        let mut watch = Watch::open(&root).unwrap();
        let line = format!(
            r#"{{"timestamp":"{}","type":"response_item","payload":{{"type":"function_call","name":"request_user_input_async"}}}}"#,
            now_utc()
        );
        let mut seen = vec![];
        for fragment in [&line[..20], &format!("{}\n", &line[20..])] {
            fs::OpenOptions::new()
                .append(true)
                .open(&file)
                .unwrap()
                .write_all(fragment.as_bytes())
                .unwrap();
            assert_eq!(
                unsafe { WaitForSingleObject(watch.ready.as_raw_handle(), 3000) },
                WAIT_OBJECT_0
            );
            watch.take(|kind| seen.push(kind)).unwrap();
            assert_eq!(seen.len(), usize::from(fragment.ends_with('\n')));
        }
        assert_eq!(seen, [Notice::Waiting]);
        drop(watch);
        fs::remove_file(&file).unwrap();
        fs::remove_dir(&root).unwrap();
    }
}
