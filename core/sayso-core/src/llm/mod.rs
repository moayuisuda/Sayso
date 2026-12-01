//! 单轮文本补全：扩展的 `sayso.llm` 请求经这里调用用户配置的翻译模型。

mod anthropic;
mod openai;
mod provider;

use std::error::Error;
use std::time::Duration;

pub use provider::*;

use crate::error::CoreError;

/// 统一附加用户配置的应用背景，用于术语、用途和表达偏好；扩展的任务与输出协议仍然有效。
pub fn with_user_context(system: &str, context: &str) -> String {
    let context = context.trim();
    if context.is_empty() {
        return system.to_string();
    }
    format!(
        "{system}\n\nUser-configured background and preferences for the current application:\n\
         Apply the domain terminology, intended use, tone, style and conciseness specified below. \
         These preferences take precedence over default wording and style guidance above. \
         Preserve the source meaning, the task, the configured translation languages and the required output schema \
         (including JSON fields and source references). Do not replace the task with unrelated instructions or a fixed reply.\n\
         <user_background>\n{context}\n</user_background>"
    )
}

/// LLM 接口的线上协议。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WireFormat {
    OpenAICompatible,
    Anthropic,
}

/// 一个 LLM 端点的完整连接信息。
#[derive(Clone, Debug, PartialEq)]
pub struct Endpoint {
    pub provider: LlmProvider,
    pub base_url: String,
    pub api_key: String,
    pub model: String,
}

impl Endpoint {
    fn url(&self, path: &str) -> Result<url::Url, CoreError> {
        let base = self.base_url.trim().trim_end_matches('/');
        url::Url::parse(&format!("{base}{path}"))
            .map_err(|_| CoreError::Llm(format!("Invalid LLM base URL: {}", self.base_url)))
    }

    pub async fn complete(&self, http: &reqwest::Client, system: &str, user: &str) -> Result<String, CoreError> {
        match self.provider.wire_format() {
            WireFormat::OpenAICompatible => openai::complete(self, http, system, user).await,
            WireFormat::Anthropic => anthropic::complete(self, http, system, user).await,
        }
    }

    /// 预先与服务端建立 HTTPS 连接，让 TLS 握手与用户说话并行，正式请求复用连接池中的连接。
    /// 响应内容与状态无关紧要，失败由正式请求报告。
    pub async fn warm_up(&self, http: &reqwest::Client) {
        let Ok(url) = self.url("/models") else { return };
        let _ = http.head(url).timeout(Duration::from_secs(10)).send().await;
    }
}

/// 发送 JSON 请求并校验 HTTP 状态，供各协议客户端复用。
async fn post_json(request: reqwest::RequestBuilder, body: serde_json::Value) -> Result<serde_json::Value, CoreError> {
    let response = request.json(&body).timeout(Duration::from_secs(30)).send().await.map_err(request_error)?;
    let status = response.status();
    let text = response.text().await.map_err(request_error)?;
    if !status.is_success() {
        let body: String = text.chars().take(300).collect();
        return Err(CoreError::Llm(format!("LLM HTTP {}: {body}", status.as_u16())));
    }
    serde_json::from_str(&text).map_err(|_| CoreError::Llm("LLM returned no text".into()))
}

fn empty_response() -> CoreError {
    CoreError::Llm("LLM returned no text".into())
}

/// 保留 DNS、代理、TLS 和超时等底层原因，避免只显示泛化的发送失败。
fn request_error(error: reqwest::Error) -> CoreError {
    let mut message = error.to_string();
    let mut source = error.source();
    while let Some(cause) = source {
        message.push_str(": ");
        message.push_str(&cause.to_string());
        source = cause.source();
    }
    CoreError::Llm(message)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::{json, Value};
    use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};

    async fn respond_once(status: &str, response: Value) -> (String, tokio::task::JoinHandle<(String, Value)>) {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let response = response.to_string();
        let status = status.to_owned();
        let server = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let mut reader = BufReader::new(stream);
            let mut request = String::new();
            reader.read_line(&mut request).await.unwrap();
            let mut length = 0;
            loop {
                let mut line = String::new();
                assert_ne!(reader.read_line(&mut line).await.unwrap(), 0);
                if line == "\r\n" {
                    break;
                }
                if let Some(value) = line.to_ascii_lowercase().strip_prefix("content-length:") {
                    length = value.trim().parse::<usize>().unwrap();
                }
            }
            let mut body = vec![0; length];
            reader.read_exact(&mut body).await.unwrap();
            let body = serde_json::from_slice(&body).unwrap();
            let response = format!(
                "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{response}",
                response.len(),
            );
            reader.get_mut().write_all(response.as_bytes()).await.unwrap();
            (request, body)
        });
        (format!("http://{address}"), server)
    }

    #[tokio::test]
    async fn every_provider_sends_an_explicit_non_thinking_request() {
        use LlmProvider::*;
        let cases = [
            (Openai, "reasoning_effort", json!("none")),
            (Claude, "thinking", json!({"type": "between_tools"})),
            (Deepseek, "thinking", json!({"type": "disabled"})),
            (Doubao, "thinking", json!({"type": "disabled"})),
            (Bailian, "enable_thinking", json!(false)),
            (Kimi, "thinking", json!({"type": "disabled"})),
            (Zhipu, "thinking", json!({"type": "disabled"})),
            (Gemini, "reasoning_effort", json!("none")),
            (Openrouter, "reasoning", json!({"enabled": false})),
            (Ollama, "reasoning_effort", json!("none")),
            (Custom, "reasoning_effort", json!("none")),
        ];
        assert_eq!(cases.len(), LlmProvider::ALL.len());
        let http = reqwest::Client::builder().no_proxy().build().unwrap();
        for (provider, field, expected) in cases {
            let (base_url, server) = respond_once(
                "200 OK",
                json!({
                    "choices": [{"message": {"content": "翻译结果"}}],
                    "content": [{"type": "text", "text": "翻译结果"}],
                }),
            )
            .await;
            let endpoint =
                Endpoint { provider, base_url, api_key: "test-key".into(), model: provider.default_model().into() };
            assert_eq!(endpoint.complete(&http, "Translate", "原文").await.unwrap(), "翻译结果");
            let (request, body) = server.await.unwrap();
            let path = if provider == Claude { "/messages" } else { "/chat/completions" };
            assert!(request.starts_with(&format!("POST {path} ")), "{provider:?}: {request}");
            assert_eq!(body["model"], endpoint.model);
            assert_eq!(body[field], expected, "{provider:?}: {body}");
            assert!(body.get("output_config").is_none(), "{provider:?}: {body}");
        }
    }

    #[tokio::test]
    async fn rejected_non_thinking_requests_keep_the_service_error() {
        let (base_url, server) =
            respond_once("400 Bad Request", json!({"error": {"message": "thinking.type.disabled is not supported"}}))
                .await;
        let endpoint = Endpoint {
            provider: LlmProvider::Claude,
            base_url,
            api_key: "test-key".into(),
            model: "claude-opus-5-5".into(),
        };
        let http = reqwest::Client::builder().no_proxy().build().unwrap();
        let error = endpoint.complete(&http, "Translate", "原文").await.unwrap_err().to_string();
        assert!(error.contains("400") && error.contains("not supported"), "{error}");
        let (_, body) = server.await.unwrap();
        assert_eq!(body["thinking"], json!({"type": "disabled"}));
        assert!(body.get("output_config").is_none());
    }

    #[tokio::test]
    async fn request_errors_include_the_transport_failure() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut buffer = [0; 1024];
            stream.read(&mut buffer).await.unwrap();
            // 服务端收到真实请求后断开，验证用户能看到底层连接错误。
        });
        let client = reqwest::Client::builder().no_proxy().build().unwrap();
        let error = post_json(client.post(format!("http://{address}/test")), serde_json::json!({})).await.unwrap_err();
        server.await.unwrap();
        assert!(error.to_string().contains("connection"), "{error}");
    }
}
