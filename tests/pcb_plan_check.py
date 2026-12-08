"""Run the bundled PCB project through the live MCP and record client-side metrics."""
import asyncio
from datetime import timedelta
import json
import os
from pathlib import Path
import sys
from time import perf_counter

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client
from mcp.types import ImageContent, TextContent


ROOT = Path(__file__).resolve().parents[1]


async def main():
    output = ROOT / "artifacts" / "pcb-assembly" / "mcp-runs"
    env = {key: value for key, value in os.environ.items() if key.startswith("TFLEX_")}
    env["TFLEX_MCP_MODE"] = "education"
    server = StdioServerParameters(command=sys.executable, args=[str(ROOT / "server" / "tflex_mcp.py")], env=env)
    start = perf_counter()
    async with stdio_client(server) as (rx, tx), ClientSession(rx, tx, read_timeout_seconds=timedelta(seconds=190)) as session:
        await session.initialize()
        request = {"plan": "pcb_demo", "output_dir": str(output)}
        build_start = perf_counter()
        reply = await session.call_tool("execute_model_plan", request)
        finished = perf_counter()
    assert not reply.isError, reply.structuredContent
    result = reply.structuredContent
    assert result["status"] == "ok" and result["demo"], result
    assert result["grs_checked"] == 14 and result["external_links_checked"], result
    assert Path(result["assemblies"][0]).is_file() and Path(result["report"]).is_file()
    assert result["pcb_thicknesses_mm"] == [{"id": "pcb_demo", "thickness": 1.6}]
    check, = result["checks"]
    assert check["intersections"] == check["unchecked_instances"] == []
    assert check["clearances"] == [{"instances": ["X1", "Крышка"], "status": "measured", "distance_mm": 0.6}]
    bounds = {item["name"]: item["bounds"] for item in check["instance_z_mm"]}
    assert abs(bounds["X1"][1] - 10.6) < 0.001 and abs(bounds["Крышка"][0] - 10.1) < 0.001
    metrics = {
        "wall_through_result_seconds": round(finished - start, 3),
        "tool_call_seconds": round(finished - build_start, 3),
        "tool_calls": 1,
        "manual_actions_after_bridge_start": 0,
        "text_response_utf8_bytes": sum(len(item.text.encode("utf-8")) for item in reply.content
                                         if isinstance(item, TextContent)),
        "tool_result_json_utf8_bytes": len(reply.model_dump_json(by_alias=True, exclude_none=True).encode("utf-8")),
        "images": sum(isinstance(item, ImageContent) for item in reply.content),
    }
    assert metrics["images"] == 0
    report = {"result": result, "client": metrics}
    path = Path(result["output_dir"]) / "mcp-report.json"
    path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    asyncio.run(main())
