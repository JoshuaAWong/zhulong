use serde::Deserialize;
use std::{
    collections::VecDeque,
    time::{Duration, Instant},
};

#[derive(Clone, Copy, Deserialize, PartialEq)]
#[serde(rename_all = "lowercase")]
pub enum Theme {
    Day,
    Night,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Config {
    pub enabled: bool,
    pub wechat: bool,
    pub qq: bool,
    pub system: bool,
    pub codex: bool,
    pub theme: Theme,
    pub lanes: usize,
    pub top_percent: u32,
    pub duration_ms: u64,
    pub opacity: u8,
    pub font_px: i32,
}

impl Config {
    pub fn parse(text: &str) -> Result<Self, Box<dyn std::error::Error>> {
        let cfg: Config = serde_json::from_str(text.trim_start_matches('\u{feff}'))?;
        if !(1..=4).contains(&cfg.lanes)
            || cfg.top_percent > 70
            || !(3000..=20000).contains(&cfg.duration_ms)
            || !(25..=100).contains(&cfg.opacity)
            || !(16..=40).contains(&cfg.font_px)
        {
            return Err("请检查轨道、位置、时长、不透明度和字号范围".into());
        }
        Ok(cfg)
    }

    pub fn accepts(&self, event: Notice) -> bool {
        self.enabled
            && match event {
                Notice::Wechat => self.wechat,
                Notice::Qq => self.qq,
                Notice::System | Notice::Monitor => self.system,
                _ => self.codex,
            }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Notice {
    Wechat,
    Qq,
    System,
    Monitor,
    Started,
    Done,
    Aborted,
    Failed,
    Waiting,
}

impl Notice {
    pub fn label(self) -> (&'static str, &'static str) {
        match self {
            Self::Wechat => ("信", "微信  ·  有新提醒"),
            Self::Qq => ("讯", "QQ  ·  有新提醒"),
            Self::System => ("警", "系统  ·  请查看错误日志"),
            Self::Monitor => ("警", "烛龙  ·  有资源告警"),
            Self::Started => ("启", "Codex  ·  任务开始"),
            Self::Done => ("成", "Codex  ·  任务完成"),
            Self::Aborted => ("止", "Codex  ·  任务中止"),
            Self::Failed => ("警", "Codex  ·  任务失败"),
            Self::Waiting => ("问", "Codex  ·  等待答复"),
        }
    }
}

// 同类提示合并，不保留账号、正文或历史。优先展示系统告警。
#[derive(Default)]
pub struct Queue {
    pending: VecDeque<(Instant, Notice)>,
    recent: Vec<(Instant, Notice)>,
}

impl Queue {
    pub fn is_empty(&self) -> bool {
        self.pending.is_empty()
    }

    pub fn push(&mut self, event: Notice, now: Instant) {
        self.recent
            .retain(|(at, _)| now.duration_since(*at) < Duration::from_secs(3));
        if self.recent.iter().any(|(_, kind)| *kind == event) {
            return;
        }
        self.recent.push((now, event));
        self.pending.retain(|(_, kind)| *kind != event);
        if matches!(event, Notice::System | Notice::Monitor) {
            self.pending.push_front((now, event));
        } else {
            self.pending.push_back((now, event));
        }
    }

    pub fn pop(&mut self, now: Instant) -> Option<Notice> {
        while let Some((at, kind)) = self.pending.pop_front() {
            if now.duration_since(at) < Duration::from_secs(30) {
                return Some(kind);
            }
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use Notice::*;
    #[test]
    fn config_and_queue() {
        let example = include_str!("../observer.example.json");
        let mut cfg = Config::parse(example).unwrap();
        assert!(!cfg.accepts(Wechat));
        cfg.enabled = true;
        cfg.qq = false;
        assert!(!cfg.accepts(Qq) && cfg.accepts(Wechat) && cfg.accepts(Done));
        assert!(Config::parse(&example.replace("8500", "0")).is_err());
        assert!(Config::parse(&example.replace("enabled", "enable")).is_err());
        let now = Instant::now();
        let mut q = Queue::default();
        for _ in 0..1000 {
            q.push(Qq, now);
        }
        q.push(System, now);
        q.push(Done, now);
        assert_eq!(q.pop(now), Some(System));
        assert_eq!(q.pop(now), Some(Qq));
        assert_eq!(q.pop(now + Duration::from_secs(31)), None);
    }
}
