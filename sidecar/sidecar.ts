/**
 * Workspace Browser — Content Filtering Sidecar
 *
 * Uses @gorhill/ubo-core (the real uBlock Origin engine) for network
 * and cosmetic filtering. Runs as a lightweight HTTP server on :19281.
 */

import { readdir, readFile, writeFile, mkdir } from "fs/promises";
import { existsSync } from "fs";
import { join } from "path";

const PORT = parseInt(process.argv[2] || "19281", 10);
const LISTS_DIR = join(import.meta.dir, "lists");

// Filter list URLs (same lists uBlock Origin uses by default)
const FILTER_LISTS: Record<string, string> = {
	"easylist": "https://easylist.to/easylist/easylist.txt",
	"easyprivacy": "https://easylist.to/easylist/easyprivacy.txt",
	"ublock-filters": "https://ublockorigin.github.io/uAssets/filters/filters.txt",
	"ublock-badware": "https://ublockorigin.github.io/uAssets/filters/badware.txt",
	"ublock-privacy": "https://ublockorigin.github.io/uAssets/filters/privacy.txt",
	"ublock-quick-fixes": "https://ublockorigin.github.io/uAssets/filters/quick-fixes.txt",
	"peter-lowe": "https://pgl.yoyo.org/adservers/serverlist.php?hostformat=hosts&showintro=1&mimetype=plaintext",
};

// Load ubo-core engine
let engine: any = null;

async function initEngine() {
	const { StaticNetFilteringEngine } = await import("@gorhill/ubo-core");
	engine = await StaticNetFilteringEngine.create();

	// Ensure lists directory exists
	if (!existsSync(LISTS_DIR)) {
		await mkdir(LISTS_DIR, { recursive: true });
	}

	// Download lists if not present
	const files = existsSync(LISTS_DIR) ? await readdir(LISTS_DIR) : [];
	if (files.length === 0) {
		console.log("No filter lists found, downloading...");
		await updateLists();
	}

	// Load all lists
	await loadLists();
}

async function updateLists(): Promise<number> {
	let count = 0;
	for (const [name, url] of Object.entries(FILTER_LISTS)) {
		try {
			console.log(`Downloading ${name}...`);
			const resp = await fetch(url);
			if (!resp.ok) {
				console.error(`Failed to download ${name}: ${resp.status}`);
				continue;
			}
			const text = await resp.text();
			await writeFile(join(LISTS_DIR, `${name}.txt`), text);
			count++;
			console.log(`Downloaded ${name} (${(text.length / 1024).toFixed(0)} KB)`);
		} catch (err) {
			console.error(`Error downloading ${name}:`, err);
		}
	}
	return count;
}

async function loadLists() {
	if (!engine) return;

	const files = existsSync(LISTS_DIR) ? await readdir(LISTS_DIR) : [];
	const lists: { name: string; raw: string }[] = [];

	for (const file of files) {
		if (!file.endsWith(".txt")) continue;
		const raw = await readFile(join(LISTS_DIR, file), "utf-8");
		lists.push({ name: file, raw });
	}

	if (lists.length > 0) {
		await engine.useLists(lists);
		console.log(`Loaded ${lists.length} filter lists`);
	}
}

// Initialize engine before starting server
await initEngine();

// HTTP server
const server = Bun.serve({
	port: PORT,
	hostname: "127.0.0.1",

	async fetch(req: Request): Promise<Response> {
		const url = new URL(req.url);

		// Health check
		if (url.pathname === "/health") {
			return Response.json({
				status: "ok",
				engine: engine != null,
				port: PORT,
			});
		}

		// Check if a URL should be blocked
		if (url.pathname === "/filter/check") {
			const targetUrl = url.searchParams.get("url");
			const type = url.searchParams.get("type") || "other";
			const domain = url.searchParams.get("domain") || "";

			if (!targetUrl) {
				return Response.json({ error: "Missing url parameter" }, { status: 400 });
			}

			if (!engine) {
				return Response.json({ blocked: false, reason: "engine not loaded" });
			}

			try {
				const result = engine.matchRequest({
					originURL: domain ? `https://${domain}/` : targetUrl,
					url: targetUrl,
					type: mapResourceType(type),
				});

				// result: 0 = no match, 1 = block, 2 = allow (exception)
				return Response.json({
					blocked: result === 1,
					result,
					url: targetUrl,
				});
			} catch (err: any) {
				return Response.json({ blocked: false, error: err.message });
			}
		}

		// Get cosmetic filters for a domain
		if (url.pathname === "/filter/cosmetic") {
			const domain = url.searchParams.get("domain");
			if (!domain) {
				return Response.json({ error: "Missing domain parameter" }, { status: 400 });
			}

			// ubo-core's StaticNetFilteringEngine focuses on network filtering.
			// Cosmetic filtering is in a separate module. For now return empty.
			// TODO: add cosmetic filtering when ubo-core exposes it
			return Response.json({ domain, css: "", scripts: "" });
		}

		// Update filter lists
		if (url.pathname === "/filter/update" && req.method === "POST") {
			const count = await updateLists();
			await loadLists();
			return Response.json({ updated: count });
		}

		// List loaded filters info
		if (url.pathname === "/filter/info") {
			const files = existsSync(LISTS_DIR) ? await readdir(LISTS_DIR) : [];
			return Response.json({
				lists: files.filter(f => f.endsWith(".txt")),
				engineLoaded: engine != null,
			});
		}

		return Response.json({ error: "Not found" }, { status: 404 });
	},
});

console.log(`Workspace Browser sidecar running on http://127.0.0.1:${PORT}`);

// Map common resource type names to ubo-core types
function mapResourceType(type: string): string {
	const map: Record<string, string> = {
		script: "script",
		image: "image",
		stylesheet: "stylesheet",
		font: "font",
		media: "media",
		xhr: "xmlhttprequest",
		fetch: "xmlhttprequest",
		websocket: "websocket",
		document: "document",
		subdocument: "sub_frame",
		iframe: "sub_frame",
		other: "other",
		main_frame: "document",
	};
	return map[type] || "other";
}
