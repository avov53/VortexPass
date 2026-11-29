//! Fragment only the first TLS record; preserve its bytes and all later traffic.
use std::{
    future::Future,
    pin::Pin,
    task::{Context, Poll},
    time::Duration,
};
use tokio::io::{AsyncRead, AsyncWrite, ReadBuf};
pub struct FirstRecord<S> {
    inner: S,
    left: Option<usize>,
    delay: Option<Pin<Box<tokio::time::Sleep>>>,
}
impl<S> FirstRecord<S> {
    pub fn new(inner: S) -> Self {
        Self {
            inner,
            left: None,
            delay: None,
        }
    }
}
impl<S: AsyncRead + Unpin> AsyncRead for FirstRecord<S> {
    fn poll_read(
        self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.get_mut().inner).poll_read(cx, buf)
    }
}
impl<S: AsyncWrite + Unpin> AsyncWrite for FirstRecord<S> {
    fn poll_write(
        self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &[u8],
    ) -> Poll<std::io::Result<usize>> {
        let me = self.get_mut();
        if let Some(delay) = me.delay.as_mut() {
            if delay.as_mut().poll(cx).is_pending() {
                return Poll::Pending;
            }
            me.delay = None;
        }
        let remaining = *me.left.get_or_insert_with(|| {
            if buf.len() >= 5 && buf[0] == 22 {
                5 + u16::from_be_bytes([buf[3], buf[4]]) as usize
            } else {
                0
            }
        });
        let len = if remaining > 0 {
            buf.len().min(64).min(remaining)
        } else {
            buf.len()
        };
        match Pin::new(&mut me.inner).poll_write(cx, &buf[..len]) {
            Poll::Ready(Ok(n)) => {
                if remaining > 0 {
                    me.left = Some(remaining.saturating_sub(n));
                    me.delay = Some(Box::pin(tokio::time::sleep(Duration::from_millis(5))));
                }
                Poll::Ready(Ok(n))
            }
            r => r,
        }
    }
    fn poll_flush(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.get_mut().inner).poll_flush(cx)
    }
    fn poll_shutdown(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.get_mut().inner).poll_shutdown(cx)
    }
}
/// Reframe ClientHello across TLS records. TLS handshake bytes and signatures remain intact.
pub fn record_split<S: AsyncRead + AsyncWrite + Unpin + Send + 'static>(
    mut remote: S,
) -> tokio::io::DuplexStream {
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    let (client, mut local) = tokio::io::duplex(65536);
    tokio::spawn(async move {
        let work = async {
            let mut header = [0; 5];
            local.read_exact(&mut header).await?;
            let size = u16::from_be_bytes([header[3], header[4]]) as usize;
            if header[0] != 22 || size > 18432 {
                return Err(std::io::Error::other("Invalid ClientHello record"));
            }
            let mut hello = vec![0; size];
            local.read_exact(&mut hello).await?;
            for part in hello.chunks(64) {
                header[3..5].copy_from_slice(&(part.len() as u16).to_be_bytes());
                remote.write_all(&header).await?;
                remote.write_all(part).await?;
                remote.flush().await?;
                tokio::time::sleep(Duration::from_millis(5)).await;
            }
            tokio::io::copy_bidirectional(&mut local, &mut remote).await?;
            Ok::<(), std::io::Error>(())
        };
        let _ = work.await;
    });
    client
}
