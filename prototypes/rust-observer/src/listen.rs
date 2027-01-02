use crate::{
    codex::Watch,
    notice::{Config, Notice},
    sources::*,
    window::{Display, FLASH, Window},
};
use std::{
    io,
    os::windows::io::{AsRawHandle, OwnedHandle},
    ptr::{null, null_mut},
    time::{Duration, Instant},
};
use windows_sys::{
    Win32::{Foundation::*, System::Threading::*, UI::WindowsAndMessaging::*},
    core::w,
};

const STOP: *const u16 = w!("Local\\Zhulong.InkObserver.Stop.v1");

pub fn stop() -> io::Result<()> {
    let stop = handle(unsafe { OpenEventW(EVENT_MODIFY_STATE, 0, STOP) })?;
    if unsafe { SetEvent(stop.as_raw_handle()) } == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok(())
}

struct Inputs {
    stop: OwnedHandle,
    shell: Option<Window>,
    logs: Vec<Subscription>,
    codex: Option<Watch>,
}

fn subscribe<T>(label: &str, result: io::Result<T>) -> Option<T> {
    match result {
        Ok(source) => {
            eprintln!("{label} 已订阅");
            Some(source)
        }
        Err(e) => {
            eprintln!("{label} 不可用，已跳过：{e}");
            None
        }
    }
}

impl Inputs {
    fn open(config: &Config, preview: bool) -> io::Result<Self> {
        let token = unsafe { CreateEventW(null(), 1, 0, if preview { null() } else { STOP }) };
        let existing = unsafe { GetLastError() } == ERROR_ALREADY_EXISTS;
        let mut inputs = Self {
            stop: handle(token)?,
            shell: None,
            logs: vec![],
            codex: None,
        };
        if preview {
            return Ok(inputs);
        }
        if existing {
            return Err(io::Error::other("已有弹幕监听实例"));
        }
        if config.wechat || config.qq {
            inputs.shell = subscribe("任务栏闪动", Window::shell());
        }
        for (source, label) in [(Notice::Qq, "QQ 推送"), (Notice::Monitor, "烛龙资源告警")]
        {
            if config.accepts(source)
                && let Some(log) = subscribe(
                    label,
                    push_query(source).and_then(|q| Subscription::new(PUSH, &q, source)),
                )
            {
                inputs.logs.push(log);
            }
        }
        if config.system
            && let Some(log) = subscribe(
                "Windows 系统告警",
                Subscription::new("System", SYSTEM, Notice::System),
            )
        {
            inputs.logs.push(log);
        }
        if config.codex {
            inputs.codex = subscribe("Codex 任务状态", Watch::new());
        }
        if inputs.shell.is_none() && inputs.codex.is_none() && inputs.logs.is_empty() {
            return Err(io::Error::other("没有可用的提醒来源"));
        }
        Ok(inputs)
    }

    fn wait(&mut self, display: &mut Display, timeout: u32) -> io::Result<bool> {
        let mut objects = vec![self.stop.as_raw_handle()];
        objects.extend(self.logs.iter().map(|l| l.ready.as_raw_handle()));
        if let Some(codex) = &self.codex {
            objects.push(codex.ready.as_raw_handle());
        }
        let idx = unsafe {
            MsgWaitForMultipleObjectsEx(
                objects.len() as u32,
                objects.as_ptr(),
                timeout,
                QS_ALLINPUT,
                MWMO_INPUTAVAILABLE,
            )
        };
        match idx {
            WAIT_OBJECT_0 => return Ok(false),
            WAIT_FAILED => return Err(io::Error::last_os_error()),
            WAIT_TIMEOUT => {}
            n if n as usize <= self.logs.len() => {
                let i = n as usize - 1;
                match self.logs[i].take() {
                    Ok(true) => display.push(self.logs[i].notice),
                    Ok(false) => {}
                    Err(e) => {
                        eprintln!("事件订阅失效，已停止该源：{e}");
                        self.logs.remove(i);
                    }
                }
            }
            n if (n as usize) < objects.len() => {
                if let Some(watcher) = &mut self.codex
                    && let Err(e) = watcher.take(|kind| display.push(kind))
                {
                    eprintln!("Codex 监听中断：{e}");
                    self.codex = None;
                }
            }
            _ => {}
        }
        let mut msg = MSG::default();
        // 消息风暴中也要给退出、文件信号与动画留出机会。
        for _ in 0..64 {
            if unsafe { PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) } == 0 {
                break;
            }
            if msg.message == WM_QUIT {
                return Ok(false);
            }
            if msg.message == FLASH && self.shell.as_ref().is_some_and(|w| w.0 == msg.hwnd) {
                if let Some(event) = flash(msg.lParam as HWND) {
                    display.push(event);
                }
            } else {
                unsafe {
                    DispatchMessageW(&msg);
                }
            }
        }
        Ok(true)
    }
}

impl Drop for Inputs {
    fn drop(&mut self) {
        if let Some(window) = &self.shell {
            unsafe {
                DeregisterShellHookWindow(window.0);
            }
        }
    }
}

pub fn run(mut cfg: Config, preview: bool) -> io::Result<()> {
    if !preview && !cfg.enabled {
        eprintln!("弹幕已关闭");
        return Ok(());
    }
    cfg.enabled = true;
    let mut display = Display::new(cfg, preview)?;
    let mut inputs = Inputs::open(&display.cfg, preview)?;
    if preview {
        for event in [Notice::Wechat, Notice::Qq, Notice::System, Notice::Done] {
            display.push(event);
        }
    }
    let mut next = Instant::now();
    loop {
        let now = Instant::now();
        let timeout = if now >= next {
            if display.frame()? {
                next = now + Duration::from_millis(33);
                33
            } else if preview {
                break;
            } else {
                INFINITE
            }
        } else {
            (next - now).as_millis().max(1) as u32
        };
        if !inputs.wait(&mut display, timeout)? {
            break;
        }
    }
    Ok(())
}
