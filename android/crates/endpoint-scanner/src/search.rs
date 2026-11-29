use crate::ProbeError;
use std::{
    future::Future,
    net::SocketAddr,
    sync::{
        atomic::{AtomicUsize, Ordering},
        Arc,
    },
    time::Duration,
};
use tokio::{
    sync::mpsc,
    task::JoinSet,
    time::{sleep_until, Instant},
};
use tokio_util::sync::CancellationToken;
#[derive(Clone, Debug)]
pub struct Sample {
    pub endpoint: SocketAddr,
    pub rtt: Result<Duration, ProbeError>,
}
#[derive(Clone, Debug)]
pub struct Ranked {
    pub endpoint: SocketAddr,
    pub attempts: usize,
    pub successes: usize,
    pub median: Duration,
    pub jitter: Duration,
}
pub fn rank(samples: &[Sample]) -> Vec<Ranked> {
    let mut groups: std::collections::BTreeMap<SocketAddr, Vec<&Sample>> = Default::default();
    for s in samples {
        groups.entry(s.endpoint).or_default().push(s);
    }
    let mut ranked = Vec::new();
    for (endpoint, values) in groups {
        let mut times: Vec<_> = values
            .iter()
            .filter_map(|s| s.rtt.as_ref().ok().copied())
            .collect();
        if times.is_empty() {
            continue;
        }
        times.sort();
        ranked.push(Ranked {
            endpoint,
            attempts: values.len(),
            successes: times.len(),
            median: times[times.len() / 2],
            jitter: times[times.len() - 1] - times[0],
        });
    }
    ranked.sort_by(|a, b| {
        (b.successes * a.attempts)
            .cmp(&(a.successes * b.attempts))
            .then_with(|| a.median.cmp(&b.median))
            .then_with(|| a.jitter.cmp(&b.jitter))
            .then_with(|| a.endpoint.cmp(&b.endpoint))
    });
    ranked
}
async fn round<P, F, E>(
    endpoints: Vec<SocketAddr>,
    probe: Arc<P>,
    cancel: CancellationToken,
    deadline: Instant,
    event: &mut E,
) -> Vec<Sample>
where
    P: Fn(usize, SocketAddr, CancellationToken) -> F + Send + Sync + 'static,
    F: Future<Output = Result<Duration, ProbeError>> + Send + 'static,
    E: FnMut(&Sample),
{
    let endpoints = Arc::new(endpoints);
    let next = Arc::new(AtomicUsize::new(0));
    let mut jobs = JoinSet::new();
    let (tx, mut rx) = mpsc::channel(64);
    let scope = cancel.child_token();
    for slot in 0..4 {
        let endpoints = endpoints.clone();
        let next = next.clone();
        let tx = tx.clone();
        let probe = probe.clone();
        let token = scope.clone();
        jobs.spawn(async move {
            loop {
                if token.is_cancelled() {
                    break;
                }
                let n = next.fetch_add(1, Ordering::Relaxed);
                let Some(&endpoint) = endpoints.get(n) else {
                    break;
                };
                let rtt = probe(slot, endpoint, token.clone()).await;
                if tx.send(Sample { endpoint, rtt }).await.is_err() {
                    break;
                }
            }
        });
    }
    drop(tx);
    let mut results = Vec::new();
    loop {
        tokio::select! {biased;_ = cancel.cancelled()=>break,_=sleep_until(deadline)=>break,item=rx.recv()=>match item{Some(item)=>{event(&item);results.push(item)},None=>break}}
    }
    scope.cancel();
    jobs.abort_all();
    while jobs.join_next().await.is_some() {}
    results
}
/// <=32 screens, <=4 protected sockets; 3 total measurements for up to 3 finalists, all inside 30 seconds.
pub async fn scan<P, F, E>(
    candidates: Vec<SocketAddr>,
    probe: P,
    cancel: CancellationToken,
    budget: Duration,
    mut event: E,
) -> Result<Vec<Ranked>, ProbeError>
where
    P: Fn(usize, SocketAddr, CancellationToken) -> F + Send + Sync + 'static,
    F: Future<Output = Result<Duration, ProbeError>> + Send + 'static,
    E: FnMut(&Sample),
{
    let deadline = Instant::now() + budget.min(Duration::from_secs(30));
    let probe = Arc::new(probe);
    let mut unique = Vec::new();
    for e in candidates {
        if !unique.contains(&e) {
            unique.push(e)
        }
        if unique.len() == 32 {
            break;
        }
    }
    let mut samples = round(unique, probe.clone(), cancel.clone(), deadline, &mut event).await;
    let finalists: Vec<_> = rank(&samples)
        .into_iter()
        .take(3)
        .map(|r| r.endpoint)
        .collect();
    for _ in 0..2 {
        if cancel.is_cancelled() {
            return Err(ProbeError::Cancelled);
        }
        if Instant::now() >= deadline {
            break;
        }
        samples.extend(
            round(
                finalists.clone(),
                probe.clone(),
                cancel.clone(),
                deadline,
                &mut event,
            )
            .await,
        );
    }
    if cancel.is_cancelled() {
        return Err(ProbeError::Cancelled);
    }
    Ok(rank(&samples)
        .into_iter()
        .filter(|r| r.attempts == 3 && r.successes >= 2)
        .collect())
}
#[cfg(test)]
mod tests {
    use super::*;
    struct Active(Arc<AtomicUsize>);
    impl Drop for Active {
        fn drop(&mut self) {
            self.0.fetch_sub(1, Ordering::SeqCst);
        }
    }
    #[tokio::test]
    async fn cancelling_inflight_scan_releases_workers() {
        let active = Arc::new(AtomicUsize::new(0));
        let observed = active.clone();
        let cancel = CancellationToken::new();
        let token = cancel.clone();
        let task = tokio::spawn(scan(
            vec!["162.159.192.1:2408".parse().unwrap()],
            move |_, _, _| {
                let active = active.clone();
                async move {
                    active.fetch_add(1, Ordering::SeqCst);
                    let _guard = Active(active);
                    std::future::pending::<Result<Duration, ProbeError>>().await
                }
            },
            token,
            Duration::from_secs(30),
            |_| {},
        ));
        while observed.load(Ordering::SeqCst) == 0 {
            tokio::task::yield_now().await;
        }
        cancel.cancel();
        let result = tokio::time::timeout(Duration::from_secs(1), task)
            .await
            .unwrap()
            .unwrap();
        assert!(matches!(result, Err(ProbeError::Cancelled)));
        assert_eq!(observed.load(Ordering::SeqCst), 0);
    }
    #[tokio::test]
    async fn deadline_returns_no_fake_finalist() {
        let result = scan(
            vec!["162.159.192.1:2408".parse().unwrap()],
            |_, _, _| async { std::future::pending::<Result<Duration, ProbeError>>().await },
            CancellationToken::new(),
            Duration::from_millis(5),
            |_| {},
        )
        .await
        .unwrap();
        assert!(result.is_empty());
    }
    #[test]
    fn stability_precedes_latency() {
        let a = "162.159.192.1:2408".parse().unwrap();
        let b = "162.159.192.2:2408".parse().unwrap();
        let samples = vec![
            Sample {
                endpoint: a,
                rtt: Ok(Duration::from_millis(1)),
            },
            Sample {
                endpoint: a,
                rtt: Err(ProbeError::Timeout),
            },
            Sample {
                endpoint: b,
                rtt: Ok(Duration::from_millis(50)),
            },
            Sample {
                endpoint: b,
                rtt: Ok(Duration::from_millis(60)),
            },
        ];
        assert_eq!(rank(&samples)[0].endpoint, b);
    }
    #[tokio::test]
    async fn bounded_parallel_and_three_samples() {
        let active = Arc::new(AtomicUsize::new(0));
        let peak = Arc::new(AtomicUsize::new(0));
        let a = active.clone();
        let p = peak.clone();
        let candidates = (1..=40)
            .map(|n| format!("162.159.192.{n}:2408").parse().unwrap())
            .collect();
        let mut count = 0;
        let result = scan(
            candidates,
            move |_, _, _| {
                let a = a.clone();
                let p = p.clone();
                async move {
                    let n = a.fetch_add(1, Ordering::SeqCst) + 1;
                    p.fetch_max(n, Ordering::SeqCst);
                    tokio::task::yield_now().await;
                    a.fetch_sub(1, Ordering::SeqCst);
                    Ok(Duration::from_millis(10))
                }
            },
            CancellationToken::new(),
            Duration::from_secs(1),
            |_| count += 1,
        )
        .await
        .unwrap();
        assert_eq!(count, 38);
        assert_eq!(result.len(), 3);
        assert!(result.iter().all(|r| r.attempts == 3));
        assert!(peak.load(Ordering::SeqCst) <= 4);
    }
    #[tokio::test]
    async fn cancelled_scan_has_no_recommendation() {
        let c = CancellationToken::new();
        c.cancel();
        let result = scan(
            vec!["162.159.192.1:2408".parse().unwrap()],
            |_, _, _| async { Ok(Duration::ZERO) },
            c,
            Duration::from_secs(1),
            |_| {},
        )
        .await;
        assert!(matches!(result, Err(ProbeError::Cancelled)));
    }
}
