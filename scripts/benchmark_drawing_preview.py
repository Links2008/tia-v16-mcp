"""同机比较两份模拟 MCP 的静态画面预览往返耗时。"""
import argparse
from collections import defaultdict
import hashlib
import json
import math
from pathlib import Path
import statistics
import time

import test_mock_protocol as protocol


def screen(count, per_layer, dense=False):
    layers = []
    for start in range(0, count, per_layer):
        items = []
        layer = len(layers)
        for i in range(start, min(start + per_layer, count)):
            left, top = (0, 0) if dense else ((i % 25) * 76, (i // 25) * 50)
            items.append(
                f"<Hmi.Screen.TextField ID='{i + 100:X}' CompositionName='ScreenItems'><AttributeList>"
                f"<Name>Cell{i}</Name><Left>{left}</Left><Top>{top}</Top><Width>64</Width><Height>44</Height>"
                f"<Text>Status {i}</Text><ForeColor>20,40,52</ForeColor><BackColor>245,247,250</BackColor>"
                "</AttributeList></Hmi.Screen.TextField>"
            )
        layers.append(
            f"<Hmi.Screen.ScreenLayer ID='{layer + 1:X}' CompositionName='Layers'>"
            f"<AttributeList><Name>L{layer}</Name><Index>{layer}</Index></AttributeList>"
            "<ObjectList>" + "".join(items) + "</ObjectList></Hmi.Screen.ScreenLayer>"
        )
    return (
        "<Document><Engineering version='V16'/><Hmi.Screen.Screen ID='0'><AttributeList>"
        "<Name>Benchmark</Name><Number>1</Number><Width>1920</Width><Height>1080</Height></AttributeList>"
        "<ObjectList>" + "".join(layers) + "</ObjectList></Hmi.Screen.Screen></Document>"
    )


def cases():
    sparse = screen(500, 100)
    return {
        "sparse60": ({"xml": screen(60, 60)}, 60, 0),
        "sparse500": ({"xml": sparse}, 500, 0),
        "dense500": ({"xml": screen(500, 500, dense=True)}, 500, 124750),
        "selected100of500": ({"xml": sparse, "layerXPath": "/Document[1]/Hmi.Screen.Screen[1]/ObjectList[1]/Hmi.Screen.ScreenLayer[3]"}, 100, 0),
    }


def inspect(client, payload):
    return client.call("tia_read_extension", module="comfort", operation="inspect_screen_drawing",
                       argumentsJson=payload)


def fingerprint(result, count, overlaps):
    assert result["previewAvailable"] and result["renderedItems"] == count
    assert result["issueCounts"]["overlap"] == overlaps
    svg = result["svg"].encode()
    return {
        "svgBytes": len(svg), "svgSha256": hashlib.sha256(svg).hexdigest(),
        "renderedItems": count, "overlapPairs": overlaps, "detailsLimited": result["detailsLimited"],
        "issues": result["issues"],
    }


def summarize(values):
    ordered = sorted(values)
    return {"samples": len(values), "p50Ms": round(statistics.median(values), 3),
            "p95Ms": round(ordered[math.ceil(.95 * len(values)) - 1], 3)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--rounds", type=int, default=3)
    parser.add_argument("--samples", type=int, default=50)
    args = parser.parse_args()
    if not (1 <= args.rounds <= 10 and 10 <= args.samples <= 100):
        parser.error("轮次限 1..10，样本数限 10..100。")
    root = args.root.resolve()
    root.mkdir(parents=True, exist_ok=False)
    executables = {name: getattr(args, name).resolve() for name in ("baseline", "candidate")}
    clients = {}
    elapsed = time.perf_counter()
    fingerprints, cold, rounds = {}, {}, []
    pooled = {name: defaultdict(list) for name in executables}
    try:
        fixtures = cases()
        first = json.dumps(fixtures["sparse500"][0])
        for name, executable in executables.items():
            protocol.EXE = executable
            clients[name] = protocol.MockClient(root / (name + "-model"), allow_writes=False)
            inspect(clients[name], first)
            cold[name] = round(protocol.CALLS[-1]["roundTripSeconds"] * 1000, 3)
        for _ in range(32):
            for client in clients.values():
                inspect(client, first)
        for round_index in range(args.rounds):
            report = {"round": round_index + 1, "cases": {}}
            for case_index, (case, (arguments, count, overlaps)) in enumerate(fixtures.items()):
                case_report = {}
                order = list(executables)
                if (round_index + case_index) % 2:
                    order.reverse()
                payload = json.dumps(arguments)
                samples = {name: [] for name in executables}
                for name in order:
                    client = clients[name]
                    proof = fingerprint(inspect(client, payload), count, overlaps)
                    if case in fingerprints:
                        assert proof == fingerprints[case], (case, name, "SVG 或诊断变化")
                    else:
                        fingerprints[case] = proof
                    for _ in range(7):
                        inspect(client, payload)
                for sample_index in range(args.samples):
                    for name in order if sample_index % 2 == 0 else reversed(order):
                        inspect(clients[name], payload)
                        samples[name].append(round(protocol.CALLS[-1]["roundTripSeconds"] * 1000, 3))
                for name, sample in samples.items():
                    pooled[name][case].extend(sample)
                    case_report[name] = {**summarize(sample), "sampleMs": sample}
                report["cases"][case] = case_report
            rounds.append(report)
            print(json.dumps({"round": report["round"], "p95": {
                case: {name: detail["p95Ms"] for name, detail in values.items()}
                for case, values in report["cases"].items()}}, ensure_ascii=False), flush=True)
    finally:
        for client in clients.values():
            client.close()
    aggregate = {case: {name: summarize(pooled[name][case]) for name in pooled} for case in cases()}
    gains = {case: round((1 - pair["candidate"]["p95Ms"] / pair["baseline"]["p95Ms"]) * 100, 2) for case, pair in aggregate.items()}
    report = {
        "passed": True, "simulation": True, "startupWarmupPerHost": 32, "warmupPerCase": 8, "cold500Ms": cold,
        "rounds": rounds, "aggregate": aggregate, "p95ImprovementPct": gains, "identicalOutput": fingerprints,
        "elapsedSeconds": time.perf_counter() - elapsed, "toolCalls": len(protocol.CALLS),
        "toolRoundTripSeconds": sum(call["roundTripSeconds"] for call in protocol.CALLS),
        "assemblies": {name: hashlib.sha256(exe.with_suffix(".dll").read_bytes()).hexdigest() for name, exe in executables.items()},
    }
    (root / "benchmark.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"aggregate": aggregate, "p95ImprovementPct": gains, "toolCalls": report["toolCalls"],
                      "elapsedSeconds": report["elapsedSeconds"]}, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    main()
