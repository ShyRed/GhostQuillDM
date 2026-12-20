-- The token totals per provider (#29) are summed from the call log over its retention. The old index on (at) alone left SQLite reading
-- every row, and so walking the overflow pages of each stored prompt and reply, to reach the token columns behind them. This index
-- covers that query, so the totals come from the index alone; it starts with at, so the pruner's "at < cutoff" uses it too and the old
-- index goes.
DROP INDEX call_log_by_time;
CREATE INDEX call_log_usage_by_time
    ON call_log (at, provider_id, provider_name, prompt_tokens, completion_tokens, reasoning_tokens, usage_estimated);
