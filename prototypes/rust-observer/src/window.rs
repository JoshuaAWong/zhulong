use crate::{
    ink::Ink,
    notice::{Config, Notice, Queue},
};
use std::{
    io,
    ptr::{null, null_mut},
    sync::atomic::{AtomicU32, Ordering},
    time::{Duration, Instant},
};
use windows_sys::{
    Win32::{
        Foundation::*,
        System::LibraryLoader::GetModuleHandleW,
        UI::{HiDpi::*, WindowsAndMessaging::*},
    },
    core::w,
};

const CLASS: *const u16 = w!("Zhulong.InkObserver");
pub const FLASH: u32 = WM_APP + 1;
static SHELL: AtomicU32 = AtomicU32::new(u32::MAX);

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    match msg {
        WM_NCHITTEST => HTTRANSPARENT as isize,
        WM_MOUSEACTIVATE => MA_NOACTIVATE as isize,
        WM_CLOSE => {
            unsafe {
                PostQuitMessage(0);
            }
            0
        }
        _ if msg == SHELL.load(Ordering::Relaxed) => {
            // HSHELL_FLASH 只转交给自己的消息循环，不向聊天程序发消息。
            if wp == 0x8006 {
                unsafe {
                    PostMessageW(hwnd, FLASH, 0, lp);
                }
            }
            0
        }
        _ => unsafe { DefWindowProcW(hwnd, msg, wp, lp) },
    }
}

pub struct Window(pub HWND);

impl Window {
    fn new() -> io::Result<Self> {
        let flags =
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST;
        let hwnd = unsafe {
            CreateWindowExW(
                flags,
                CLASS,
                w!("烛龙 · 墨信"),
                WS_POPUP,
                0,
                0,
                0,
                0,
                null_mut(),
                null_mut(),
                GetModuleHandleW(null()),
                null(),
            )
        };
        if hwnd.is_null() {
            return Err(io::Error::last_os_error());
        }
        Ok(Self(hwnd))
    }

    pub fn shell() -> io::Result<Self> {
        let receiver = Self::new()?;
        unsafe {
            let message = RegisterWindowMessageW(w!("SHELLHOOK"));
            if message == 0 || RegisterShellHookWindow(receiver.0) == 0 {
                return Err(io::Error::last_os_error());
            }
            SHELL.store(message, Ordering::Relaxed);
        }
        Ok(receiver)
    }
}

impl Drop for Window {
    fn drop(&mut self) {
        unsafe {
            DestroyWindow(self.0);
        }
    }
}

struct Line {
    ink: Ink,
    window: Window,
    start: Instant,
    last_alpha: u8,
}

impl Line {
    fn draw(&mut self, pos: POINT, alpha: u8) -> io::Result<()> {
        let hwnd = self.window.0;
        if self.last_alpha != alpha {
            self.ink.show(hwnd, pos, alpha)?;
            if self.last_alpha == 0
                && unsafe {
                    SetWindowPos(
                        hwnd,
                        HWND_TOPMOST,
                        0,
                        0,
                        0,
                        0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW,
                    )
                } == 0
            {
                return Err(io::Error::last_os_error());
            }
            self.last_alpha = alpha;
        } else if unsafe {
            SetWindowPos(
                hwnd,
                null_mut(),
                pos.x,
                pos.y,
                0,
                0,
                SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER,
            )
        } == 0
        {
            return Err(io::Error::last_os_error());
        }
        Ok(())
    }
}

pub struct Display {
    lanes: Vec<Option<Line>>,
    queue: Queue,
    pub cfg: Config,
    preview: bool,
}

impl Display {
    pub fn new(cfg: Config, preview: bool) -> io::Result<Self> {
        unsafe {
            SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            let class = WNDCLASSW {
                hInstance: GetModuleHandleW(null()),
                lpfnWndProc: Some(proc),
                lpszClassName: CLASS,
                ..Default::default()
            };
            if RegisterClassW(&class) == 0 {
                return Err(io::Error::last_os_error());
            }
        }
        Ok(Self {
            lanes: (0..cfg.lanes).map(|_| None).collect(),
            queue: Queue::default(),
            cfg,
            preview,
        })
    }

    pub fn push(&mut self, event: Notice) {
        if self.cfg.accepts(event) {
            self.queue.push(event, Instant::now());
        }
    }

    pub fn frame(&mut self) -> io::Result<bool> {
        if self.queue.is_empty() && self.lanes.iter().all(Option::is_none) {
            return Ok(false);
        }
        let now = Instant::now();
        let duration = Duration::from_millis(self.cfg.duration_ms);
        let mut area = RECT::default();
        if unsafe { SystemParametersInfoW(SPI_GETWORKAREA, 0, (&raw mut area).cast(), 0) } == 0 {
            return Err(io::Error::last_os_error());
        }
        let height = area.bottom - area.top;
        let px = (self.cfg.font_px * unsafe { GetDpiForSystem() } as i32 / 96)
            .min(height / (self.cfg.lanes as i32 * 3))
            .min((area.right - area.left) / 22)
            .clamp(12, 120);
        let step = px * 9 / 4;
        let top = area.top
            + (height * self.cfg.top_percent as i32 / 100)
                .min(height - step * self.cfg.lanes as i32)
                .max(0);
        for (i, slot) in self.lanes.iter_mut().enumerate() {
            if slot
                .as_ref()
                .is_some_and(|line| now.duration_since(line.start) >= duration)
            {
                *slot = None;
            }
            if slot.is_none()
                && let Some(event) = self.queue.pop(now)
            {
                let ink = Ink::paint(event, px, self.cfg.theme, self.preview)?;
                *slot = Some(Line {
                    ink,
                    window: Window::new()?,
                    start: now,
                    last_alpha: 0,
                });
            }
            let Some(line) = slot else {
                continue;
            };
            let t = now.duration_since(line.start).as_secs_f32() / duration.as_secs_f32();
            let fade = ((1. - t).min(t) * 16.).clamp(0., 1.);
            let opacity = (fade * 2.55 * self.cfg.opacity as f32).round().max(1.) as u8;
            let distance = area.right - area.left - line.ink.size.cx;
            let x = area.left + ((1. - t) * distance as f32).round() as i32;
            line.draw(
                POINT {
                    x,
                    y: top + i as i32 * step,
                },
                opacity,
            )?;
        }
        Ok(self.lanes.iter().any(Option::is_some))
    }
}
