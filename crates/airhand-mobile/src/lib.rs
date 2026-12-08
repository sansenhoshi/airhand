//! Airhand 的手机核心：Android（JNI，`android/native`）和 iOS（C ABI，`ios/native`）共用。
//!
//! * [`ctl`]：控制端（看 / 操作别的设备），包装 `airhand_link` 的控制端服务；
//! * [`host`]：被控端（手机被别人看 / 操作）：网络部分在这里，采集、编码、注入输入在各平台自己那边；
//! * 数据交换尽量简单：命令和事件是 JSON 字符串，画面 / 声音是字节。核心不回调界面：
//!   界面的线程用 `poll*` 阻塞地取（见 [`queue`]）。

pub mod ctl;
pub mod files;
pub mod host;
pub mod queue;
pub mod rt;
mod session_queue;

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct RawInterface {
    name: String,
    ip: String,
    #[serde(default)]
    point_to_point: bool,
}

/// 同步平台侧观察到的活动网卡地址（Android 11+ Netlink `getifaddrs` 受限时补全 Wi-Fi / 热点 / 有线候选）。
/// 自动剥离 Android `Inet6Address` 附带的 `%wlan0` 作用域后缀，跳过无法解析的项。
pub fn set_network_interfaces(json: &str) -> anyhow::Result<()> {
    let raw: Vec<RawInterface> = serde_json::from_str(json)?;
    let parsed = parse_platform_interfaces(raw);
    airhand_link::direct::set_platform_interfaces(parsed);
    Ok(())
}

fn parse_platform_interfaces(raw: Vec<RawInterface>) -> Vec<airhand_link::direct::PlatformInterface> {
    raw.into_iter()
        .filter_map(|item| {
            let clean = item.ip.trim().split('%').next()?.trim();
            let ip: std::net::IpAddr = clean.parse().ok()?;
            Some(airhand_link::direct::PlatformInterface {
                name: item.name,
                ip,
                point_to_point: item.point_to_point,
            })
        })
        .collect()
}

pub fn hex(b: &[u8]) -> String {
    b.iter().map(|b| format!("{b:02x}")).collect()
}

pub fn unhex<const N: usize>(s: &str) -> Option<[u8; N]> {
    let s = s.trim();
    if s.len() != N * 2 {
        return None;
    }
    let mut out = [0u8; N];
    for (i, b) in out.iter_mut().enumerate() {
        *b = u8::from_str_radix(s.get(i * 2..i * 2 + 2)?, 16).ok()?;
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hex_roundtrip() {
        let b = [0u8, 1, 0xab, 0xff];
        assert_eq!(hex(&b), "0001abff");
        assert_eq!(unhex::<4>("0001abff"), Some(b));
        assert_eq!(unhex::<4>("0001ABFF"), Some(b));
        assert_eq!(unhex::<4>("0001ab"), None);
        assert_eq!(unhex::<2>("zzzz"), None);
    }

    #[test]
    fn platform_interface_json_strips_ipv6_zone_and_skips_invalid_entries() {
        let raw: Vec<RawInterface> = serde_json::from_str(
            r#"[
                {"name":"wlan0","ip":"2408:8207::1%wlan0","pointToPoint":false},
                {"name":"ap0","ip":" 192.168.43.1 "},
                {"name":"tun0","ip":"10.8.0.2","pointToPoint":true},
                {"name":"broken","ip":"not-an-ip"}
            ]"#,
        )
        .unwrap();
        let parsed = parse_platform_interfaces(raw);
        assert_eq!(
            parsed,
            vec![
                airhand_link::direct::PlatformInterface {
                    name: "wlan0".into(),
                    ip: "2408:8207::1".parse().unwrap(),
                    point_to_point: false,
                },
                airhand_link::direct::PlatformInterface {
                    name: "ap0".into(),
                    ip: "192.168.43.1".parse().unwrap(),
                    point_to_point: false,
                },
                airhand_link::direct::PlatformInterface {
                    name: "tun0".into(),
                    ip: "10.8.0.2".parse().unwrap(),
                    point_to_point: true,
                },
            ]
        );
        set_network_interfaces("[]").unwrap();
    }
}
