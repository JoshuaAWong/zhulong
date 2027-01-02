use crate::notice::Notice;
use std::{
    io,
    os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle},
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::*,
    Security::{
        Authorization::ConvertSidToStringSidW, GetTokenInformation, TOKEN_QUERY, TOKEN_USER,
        TokenUser,
    },
    System::{EventLog::*, Threading::*},
    UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId},
};

pub fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain([0]).collect()
}

pub fn handle(raw: HANDLE) -> io::Result<OwnedHandle> {
    if raw.is_null() || raw == INVALID_HANDLE_VALUE {
        Err(io::Error::last_os_error())
    } else {
        Ok(unsafe { OwnedHandle::from_raw_handle(raw) })
    }
}

pub fn signal() -> io::Result<OwnedHandle> {
    handle(unsafe { CreateEventW(null(), 0, 0, null()) })
}

fn current_sid() -> io::Result<String> {
    let mut token = null_mut();
    let mut data = [0usize; 64];
    let mut used = 0;
    let mut text = null_mut();
    unsafe {
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return Err(io::Error::last_os_error());
        }
        let token = handle(token)?;
        if GetTokenInformation(
            token.as_raw_handle(),
            TokenUser,
            data.as_mut_ptr().cast(),
            size_of_val(&data) as u32,
            &mut used,
        ) == 0
        {
            return Err(io::Error::last_os_error());
        }
        let user = &*data.as_ptr().cast::<TOKEN_USER>();
        if ConvertSidToStringSidW(user.User.Sid, &mut text) == 0 {
            return Err(io::Error::last_os_error());
        }
        let len = (0..).take_while(|i| *text.add(*i) != 0).count();
        let sid = String::from_utf16_lossy(std::slice::from_raw_parts(text, len));
        LocalFree(text.cast());
        Ok(sid)
    }
}

pub const PUSH: &str = "Microsoft-Windows-PushNotification-Platform/Operational";
pub const SYSTEM: &str = "*[System[Level=1 or Level=2 or (EventID=2004 and Provider[@Name='Microsoft-Windows-Resource-Exhaustion-Detector'])]]";

pub fn push_query(source: Notice) -> io::Result<String> {
    let id = match source {
        Notice::Qq => "QQ",
        Notice::Monitor => "Zhulong.Monitor",
        _ => return Err(io::Error::other("不支持的推送来源")),
    };
    let sid = current_sid()?;
    // 当前系统的 3052 没有 NotificationType，仅旧提交事件 3053 需核对 toast。
    Ok(format!(
        "*[System[Security[@UserID='{sid}']] and EventData[Data[@Name='AppUserModelId']='{id}'] and (System[EventID=3052] or (System[EventID=3053] and EventData[Data[@Name='NotificationType']='toast']))]"
    ))
}

pub struct Subscription {
    log: EVT_HANDLE,
    pub ready: OwnedHandle,
    pub notice: Notice,
}

impl Subscription {
    fn ready_event() -> io::Result<OwnedHandle> {
        // 首次主动调用 EvtNext，读空后手工重置，再由事件日志服务唤醒。
        handle(unsafe { CreateEventW(null(), 1, 1, null()) })
    }

    pub fn new(name: &str, filter: &str, notice: Notice) -> io::Result<Self> {
        let ready = Self::ready_event()?;
        let name = wide(name);
        let mut flag = EVT_VARIANT::default();
        let mut used = 0;
        unsafe {
            let cfg = EvtOpenChannelConfig(0, name.as_ptr(), 0);
            if cfg == 0 {
                return Err(io::Error::last_os_error());
            }
            let enabled = EvtGetChannelConfigProperty(
                cfg,
                EvtChannelConfigEnabled,
                0,
                size_of_val(&flag) as u32,
                &mut flag,
                &mut used,
            ) != 0
                && flag.Type == EvtVarTypeBoolean as u32
                && flag.Anonymous.BooleanVal != 0;
            EvtClose(cfg);
            if !enabled {
                return Err(io::Error::other("事件通道未启用或不可用"));
            }
            let log = EvtSubscribe(
                0,
                ready.as_raw_handle(),
                name.as_ptr(),
                wide(filter).as_ptr(),
                0,
                null(),
                None,
                EvtSubscribeToFutureEvents,
            );
            if log == 0 {
                return Err(io::Error::last_os_error());
            }
            Ok(Self { log, ready, notice })
        }
    }

    // 操作系统先过滤，只消费事件句柄，不展开 XML、内容或会话名。
    pub fn take(&self) -> io::Result<bool> {
        let mut events = [0isize; 32];
        let mut count = 0;
        unsafe {
            if EvtNext(
                self.log,
                events.len() as u32,
                events.as_mut_ptr(),
                0,
                0,
                &mut count,
            ) == 0
            {
                return match GetLastError() {
                    ERROR_NO_MORE_ITEMS | ERROR_TIMEOUT => {
                        ResetEvent(self.ready.as_raw_handle());
                        Ok(false)
                    }
                    _ => Err(io::Error::last_os_error()),
                };
            }
            for event in &events[..count as usize] {
                EvtClose(*event);
            }
        }
        Ok(count != 0)
    }
}

impl Drop for Subscription {
    fn drop(&mut self) {
        unsafe {
            EvtClose(self.log);
        }
    }
}

fn chat_app(path: &str) -> Option<Notice> {
    let file = path.rsplit('\\').next()?;
    if file.eq_ignore_ascii_case("wechat.exe") || file.eq_ignore_ascii_case("weixin.exe") {
        Some(Notice::Wechat)
    } else if file.eq_ignore_ascii_case("qq.exe") {
        Some(Notice::Qq)
    } else {
        None
    }
}

// 闪动只是请求关注。仅查窗口属主映像名，不向客户端窗口发送消息。
pub fn flash(hwnd: HWND) -> Option<Notice> {
    let mut pid = 0;
    let mut foreground = 0;
    let mut buf = [0; 1024];
    let mut len = buf.len() as u32;
    unsafe {
        GetWindowThreadProcessId(hwnd, &mut pid);
        GetWindowThreadProcessId(GetForegroundWindow(), &mut foreground);
        if pid == 0 || pid == foreground {
            return None;
        }
        let process = handle(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid)).ok()?;
        if QueryFullProcessImageNameW(process.as_raw_handle(), 0, buf.as_mut_ptr(), &mut len) == 0 {
            return None;
        }
    }
    chat_app(&String::from_utf16_lossy(&buf[..len as usize]))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_image_only() {
        assert_eq!(chat_app(r"D:\微信\Weixin.exe"), Some(Notice::Wechat));
        assert_eq!(chat_app(r"D:\Old\WeChat.exe"), Some(Notice::Wechat));
        assert_eq!(chat_app(r"D:\NT\qq.exe"), Some(Notice::Qq));
        assert_eq!(chat_app(r"D:\Weixin.exe\QQMusic.exe"), None);
        assert_eq!(chat_app(r"D:\NotWeChat.exe"), None);
    }

    #[test]
    #[ignore = "只在验收机上旁观两次自然到达的系统事件，最长十分钟。"]
    fn future_wakeups() {
        let sub = Subscription::new("System", "*", Notice::System).unwrap();
        for _ in 0..2 {
            while sub.take().unwrap() {}
            assert_eq!(
                unsafe { WaitForSingleObject(sub.ready.as_raw_handle(), 300000) },
                WAIT_OBJECT_0
            );
            assert!(sub.take().unwrap());
        }
    }

    #[test]
    #[ignore = "只在有对应历史事件的 Windows 验收机上运行。不展示、不读取正文。"]
    fn existing_log_filters() {
        for (channel, filter, kind) in [
            ("System", SYSTEM.to_owned(), Notice::System),
            (PUSH, push_query(Notice::Qq).unwrap(), Notice::Qq),
        ] {
            let ready = Subscription::ready_event().unwrap();
            let log = unsafe {
                EvtSubscribe(
                    0,
                    ready.as_raw_handle(),
                    wide(channel).as_ptr(),
                    wide(&filter).as_ptr(),
                    0,
                    null(),
                    None,
                    EvtSubscribeStartAtOldestRecord,
                )
            };
            assert_ne!(log, 0, "{kind:?} {:?}", io::Error::last_os_error());
            let sub = Subscription {
                log,
                ready,
                notice: kind,
            };
            assert_eq!(
                unsafe { WaitForSingleObject(sub.ready.as_raw_handle(), 5000) },
                WAIT_OBJECT_0,
                "{kind:?}"
            );
            assert!(sub.take().unwrap(), "{kind:?}");
        }
    }
}
