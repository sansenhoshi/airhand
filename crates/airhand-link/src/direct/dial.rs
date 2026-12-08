//! Race signaled candidates with a port learned from this round's authenticated punch.
use std::{future::Future, net::SocketAddr};

use anyhow::{Result, anyhow};
use quinn::{ClientConfig, Connection, Endpoint};
use tokio::{sync::mpsc, task::JoinSet};

use super::{canonical, diagnostics::{self, Trace}, tls};

/// The caller owns the round deadline. A failed or slow advertised address
/// must not cancel other attempts, including one whose punch arrives later.
pub(super) async fn race<T, F, Fut>(
    endpoint: &Endpoint,
    config: ClientConfig,
    advertised: &[SocketAddr],
    observed: &mut mpsc::Receiver<SocketAddr>,
    trace: Trace,
    finish: F,
) -> Result<T>
where
    T: Send + 'static,
    F: Fn(usize, SocketAddr, Connection) -> Fut + Clone + Send + 'static,
    Fut: Future<Output = Result<T>> + Send + 'static,
{
    let mut attempts = JoinSet::new();
    let spawn = |attempts: &mut JoinSet<Result<T>>, index, addr, learned| {
        let config = config.clone();
        let endpoint = endpoint.clone();
        let finish = finish.clone();
        attempts.spawn(async move {
            trace.dial(index, addr, if learned { "observed-port-start" } else { "start" });
            let conn = endpoint.connect_with(config, addr, tls::SERVER_NAME)
                .inspect_err(|_| trace.dial(index, addr, "connect-setup-failed"))?
                .await.inspect_err(|err| trace.dial(index, addr, diagnostics::failure(err)))?;
            trace.dial(index, addr, "handshake-ok");
            finish(index, addr, conn).await
        });
    };
    for (index, &addr) in advertised.iter().enumerate() {
        spawn(&mut attempts, index, addr, false);
    }
    let mut learned = Vec::new();
    let mut watching = !advertised.is_empty();
    let mut last = anyhow!("no usable direct candidate");
    loop {
        tokio::select! {
            packet = observed.recv(), if watching => match packet {
                Some(source) => {
                    let addr = canonical(source);
                    // No scans or arbitrary IPs: only a new port on an IP the
                    // authenticated peer already offered, from this round's cookie.
                    if addr.port() != 0 && learned.len() < airhand_proto::session::MAX_DIRECT_ADDRS
                        && advertised.iter().any(|a| canonical(*a).ip() == addr.ip())
                        && !advertised.iter().any(|a| canonical(*a) == addr) && !learned.contains(&addr)
                    {
                        let index = advertised.len() + learned.len();
                        learned.push(addr);
                        spawn(&mut attempts, index, addr, true);
                    }
                }
                None => watching = false,
            },
            Some(done) = attempts.join_next(), if !attempts.is_empty() => match done {
                Ok(Ok(result)) => return Ok(result),
                Ok(Err(err)) => last = err,
                Err(err) => last = err.into(),
            },
            else => return Err(last),
        }
    }
}

#[cfg(test)]
mod tests;
