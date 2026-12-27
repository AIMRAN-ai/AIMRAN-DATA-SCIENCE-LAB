//! Private, line-delimited transport. Reuse the HTTP router without opening a socket.
use axum::{Router, body::{Body, to_bytes}, http::Request};
use serde::Deserialize;
use std::io::{self, BufRead, Write};
use tower::Service;

#[derive(Deserialize)]
struct Message {
    method: String,
    path: String,
    body: String,
}

pub async fn serve(mut app: Router) -> anyhow::Result<()> {
    for line in io::stdin().lock().lines() {
        let message: Message = serde_json::from_str(&line?)?;
        let request = Request::builder()
            .method(message.method.as_str())
            .uri(message.path)
            .header("content-type", "application/json")
            .body(Body::from(message.body))?;
        let response = app.call(request).await?;
        let status = response.status().as_u16();
        let bytes = to_bytes(response.into_body(), 16 * 1024 * 1024).await?;
        let result = serde_json::json!({"status":status,"body":String::from_utf8_lossy(&bytes)});
        let mut out = io::stdout().lock();
        writeln!(out, "{result}")?;
        out.flush()?;
    }
    Ok(())
}
