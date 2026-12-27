"""
LLM provider router with offline-first Ollama priority and cloud fallback.
"""
from __future__ import annotations

import json
import logging
import os
import urllib.request
from dataclasses import dataclass
from typing import TYPE_CHECKING, Any

if TYPE_CHECKING:
    from src.aimran_config import AIAgentConfig

logger = logging.getLogger(__name__)


@dataclass
class LLMResponse:
    """Result from a single LLM completion."""

    content: str
    model: str
    provider: str          # "ollama" | "anthropic" | "openai" | "google" | "none"
    tokens_used: int = 0
    cached: bool = False


class LLMProviderError(Exception):
    """Raised when all providers fail."""


class LLMRouter:
    """
    Routes LLM completion requests through an ordered fallback chain:

    1. Ollama (local, offline-first, zero API cost)
    2. Anthropic Claude (cloud, requires ANTHROPIC_API_KEY)
    3. Google Gemini (cloud, requires GOOGLE_API_KEY)
    4. OpenAI GPT (cloud, requires OPENAI_API_KEY)

    If no provider is available, operations return a graceful degradation
    response with provider="none" and a placeholder message.

    Args:
        config: AIAgentConfig from aimran.toml.
    """

    OLLAMA_BASE = "http://localhost:11434"

    def __init__(self, config: AIAgentConfig) -> None:
        """Initialise the router with an ``AIAgentConfig``."""
        self._config = config

    def detect_available(self) -> list[str]:
        """Return list of available provider names in priority order."""
        available: list[str] = []
        try:
            if self._ollama_available():
                available.append("ollama")
            if os.getenv("ANTHROPIC_API_KEY"):
                available.append("anthropic")
            if os.getenv("GOOGLE_API_KEY"):
                available.append("google")
            if os.getenv("OPENAI_API_KEY"):
                available.append("openai")
        except Exception as exc:
            logger.warning("detect_available failed: %s", exc)
        return available

    def is_available(self) -> bool:
        """Return True if at least one LLM provider is reachable."""
        try:
            return len(self.detect_available()) > 0
        except Exception as exc:
            logger.warning("is_available failed: %s", exc)
            return False

    def complete(
        self,
        messages: list[dict[str, Any]],
        system: str = "",
        max_tokens: int = 4096,
    ) -> LLMResponse:
        """
        Route a chat completion request to the best available provider.

        Args:
            messages: OpenAI-format message list: [{"role": "user", "content": "..."}]
            system:   Optional system prompt.
            max_tokens: Maximum tokens in the response.

        Returns:
            LLMResponse. If no provider is available, returns a response with
            provider="none" and content explaining explore-only mode.
        """
        try:
            providers = self.detect_available()
            default_prov = getattr(self._config, "default_provider", "ollama")
            if default_prov in providers:
                providers.remove(default_prov)
                providers.insert(0, default_prov)

            dispatch = {
                "ollama": self._complete_ollama,
                "anthropic": self._complete_anthropic,
                "google": self._complete_google,
                "openai": self._complete_openai,
            }

            for provider in providers:
                handler = dispatch.get(provider)
                if handler is None:
                    continue
                try:
                    return handler(messages, system, max_tokens)
                except LLMProviderError as exc:
                    logger.warning("Provider %s failed: %s", provider, exc)
                except Exception as exc:
                    logger.warning("Unexpected error from provider %s: %s", provider, exc)
        except Exception as exc:
            logger.warning("complete routing failed: %s", exc)

        return LLMResponse(
            content=(
                "No LLM provider is currently available. Running in explore-only mode "
                "(start Ollama locally or set ANTHROPIC_API_KEY / GOOGLE_API_KEY / "
                "OPENAI_API_KEY)."
            ),
            model="none",
            provider="none",
            tokens_used=0,
            cached=False,
        )

    def _ollama_available(self) -> bool:
        """Check if Ollama is running and the configured model is available."""
        try:
            url = f"{self.OLLAMA_BASE}/api/tags"
            req = urllib.request.Request(url, method="GET")
            with urllib.request.urlopen(req, timeout=1.0) as resp:
                data = json.loads(resp.read().decode("utf-8"))
            models = data.get("models", [])
            target_model = getattr(self._config, "default_model", "")
            if not target_model:
                return bool(models)
            names = [str(m.get("name", "")) for m in models if isinstance(m, dict)]
            return any(
                target_model == name or name.startswith(target_model)
                for name in names
            )
        except Exception:
            return False

    def _complete_ollama(
        self, messages: list[dict[str, Any]], system: str, max_tokens: int
    ) -> LLMResponse:
        """
        Call the Ollama HTTP API.
        POST http://localhost:11434/api/chat
        Body: {"model": "...", "messages": [...], "stream": false}
        Uses urllib (stdlib) — no requests/httpx required.
        """
        try:
            model = getattr(self._config, "default_model", "qwen2.5-coder:7b")
            full_messages: list[dict[str, Any]] = []
            if system:
                full_messages.append({"role": "system", "content": system})
            full_messages.extend(messages)

            payload = json.dumps(
                {
                    "model": model,
                    "messages": full_messages,
                    "stream": False,
                    "options": {"num_predict": max_tokens},
                }
            ).encode("utf-8")

            req = urllib.request.Request(
                f"{self.OLLAMA_BASE}/api/chat",
                data=payload,
                headers={"Content-Type": "application/json"},
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=60.0) as resp:
                body = json.loads(resp.read().decode("utf-8"))

            content = str(body.get("message", {}).get("content", ""))
            tokens = int(
                body.get("eval_count", 0) + body.get("prompt_eval_count", 0)
            )
            return LLMResponse(
                content=content,
                model=model,
                provider="ollama",
                tokens_used=tokens,
            )
        except Exception as exc:
            raise LLMProviderError(f"Ollama completion failed: {exc}") from exc

    def _complete_anthropic(
        self, messages: list[dict[str, Any]], system: str, max_tokens: int
    ) -> LLMResponse:
        """Call Anthropic's API. Lazily imports anthropic package."""
        try:
            import anthropic  # type: ignore[import-not-found]

            api_key = os.getenv("ANTHROPIC_API_KEY")
            if not api_key:
                raise LLMProviderError("ANTHROPIC_API_KEY not set")

            model = "claude-3-5-sonnet-latest"
            client = anthropic.Anthropic(api_key=api_key)
            kwargs: dict[str, Any] = {
                "model": model,
                "max_tokens": max_tokens,
                "messages": messages,
            }
            if system:
                kwargs["system"] = system

            resp = client.messages.create(**kwargs)
            content_parts = [
                 getattr(block, "text", "")
                for block in getattr(resp, "content", [])
            ]
            usage = getattr(resp, "usage", None)
            tokens = (
                int(getattr(usage, "input_tokens", 0))
                + int(getattr(usage, "output_tokens", 0))
                if usage
                else 0
            )
            return LLMResponse(
                content="".join(content_parts),
                model=model,
                provider="anthropic",
                tokens_used=tokens,
            )
        except LLMProviderError:
            raise
        except Exception as exc:
            raise LLMProviderError(f"Anthropic completion failed: {exc}") from exc

    def _complete_openai(
        self, messages: list[dict[str, Any]], system: str, max_tokens: int
    ) -> LLMResponse:
        """Call OpenAI's API. Lazily imports openai package."""
        try:
            import openai  # type: ignore[import-not-found]

            if not os.getenv("OPENAI_API_KEY"):
                raise LLMProviderError("OPENAI_API_KEY not set")

            model = "gpt-4o-mini"
            client = openai.OpenAI()
            full_messages: list[dict[str, Any]] = []
            if system:
                full_messages.append({"role": "system", "content": system})
            full_messages.extend(messages)

            resp = client.chat.completions.create(
                model=model,
                messages=full_messages,  # type: ignore[arg-type]
                max_tokens=max_tokens,
            )
            choice = resp.choices[0]
            content = str(choice.message.content or "")
            tokens = int(resp.usage.total_tokens) if resp.usage else 0
            return LLMResponse(
                content=content,
                model=model,
                provider="openai",
                tokens_used=tokens,
            )
        except LLMProviderError:
            raise
        except Exception as exc:
            raise LLMProviderError(f"OpenAI completion failed: {exc}") from exc

    def _complete_google(
        self, messages: list[dict[str, Any]], system: str, max_tokens: int
    ) -> LLMResponse:
        """Call Google Gemini's API. Lazily imports google.generativeai package."""
        try:
            import google.generativeai as genai  # type: ignore[import-not-found]

            api_key = os.getenv("GOOGLE_API_KEY")
            if not api_key:
                raise LLMProviderError("GOOGLE_API_KEY not set")

            model_name = "gemini-1.5-flash"
            genai.configure(api_key=api_key)
            prompt_parts: list[str] = []
            if system:
                prompt_parts.append(f"System: {system}")
            for msg in messages:
                role = msg.get("role", "user")
                text = msg.get("content", "")
                prompt_parts.append(f"{role}: {text}")

            gen_model = genai.GenerativeModel(model_name)
            resp = gen_model.generate_content("\n".join(prompt_parts))
            content = str(getattr(resp, "text", ""))
            return LLMResponse(
                content=content,
                model=model_name,
                provider="google",
                tokens_used=0,
            )
        except LLMProviderError:
            raise
        except Exception as exc:
            raise LLMProviderError(f"Google Gemini completion failed: {exc}") from exc
