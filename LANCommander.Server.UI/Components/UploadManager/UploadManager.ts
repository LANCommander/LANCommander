import { sendFile, UploadCancelledError, UploadInitResponse, UploadTransport, UploadWriteResult } from './ResumableUpload';

const InitRoute = "/api/Upload/Init";
const OffsetHeader = "Upload-Offset";

/** Used only if the server doesn't say how big pieces should be. */
const FallbackChunkSize = 1024 * 1024 * 50;

/** How long a request may go without sending a byte before it's treated as failed. */
const StallTimeoutMilliseconds = 60 * 1000;

/** How often progress goes to .NET; every XHR progress event would flood the circuit. */
const ProgressIntervalMilliseconds = 250;

interface ActiveUpload {
    uploadId: string;
    transport: BrowserUploadTransport;
}

// Keeps uploads going in the background for UploadTracker, so they survive the dialog that started them.
export class UploadManager {
    private static _instance: UploadManager;
    private _dotNetRef: any;
    private _uploads: Map<string, ActiveUpload> = new Map();

    public static Create(): UploadManager {
        if (!UploadManager._instance)
            UploadManager._instance = new UploadManager();

        return UploadManager._instance;
    }

    Initialize(dotNetRef: any) {
        this._dotNetRef = dotNetRef;
    }

    /**
     * Uploads the file picked in `fileInputId`. With an `objectKey` it replaces that archive's file, which
     * keeps serving the old one until the upload completes; without, it becomes a new archive.
     */
    async StartUpload(uploadId: string, fileInputId: string, storageLocationId: string, objectKey: string) {
        const fileInput = document.getElementById(fileInputId) as HTMLInputElement;

        if (!fileInput?.files?.length)
            return;

        const file = fileInput.files.item(0)!;
        const transport = new BrowserUploadTransport(file);

        this._uploads.set(uploadId, { uploadId, transport });

        const progress = new ProgressReporter(file.size, (percent, rate) =>
            this._dotNetRef?.invokeMethodAsync('JSOnUploadProgress', uploadId, percent, rate));

        try {
            const init = await transport.init(storageLocationId, objectKey);

            const storedAs = await sendFile(
                transport,
                init,
                file.size,
                FallbackChunkSize,
                position => progress.report(position),
                () => transport.cancelled);

            progress.flush();

            this._dotNetRef?.invokeMethodAsync('JSOnUploadComplete', uploadId, storedAs);
        } catch (ex) {
            if (ex instanceof UploadCancelledError || transport.cancelled)
                return;

            const message = ex instanceof Error ? ex.message : String(ex);

            this._dotNetRef?.invokeMethodAsync('JSOnUploadError', uploadId, message);

            console.error(`Upload ${uploadId} failed: ${message}`);
        } finally {
            this._uploads.delete(uploadId);
        }
    }

    CancelUpload(uploadId: string) {
        const upload = this._uploads.get(uploadId);

        if (upload) {
            upload.transport.cancel();
            this._uploads.delete(uploadId);
        }
    }

    GetActiveUploadIds(): string[] {
        return Array.from(this._uploads.keys());
    }
}

/** Turns byte positions into the percentage and speed UploadTracker shows, at a bounded rate. */
class ProgressReporter {
    private lastSent = 0;
    private rateWindowStart = performance.now();
    private rateWindowPosition = 0;
    private rate = 0;
    private position = 0;

    constructor(private readonly size: number, private readonly send: (percent: number, rate: number) => void) {
    }

    report(position: number) {
        const now = performance.now();

        // Going backwards means a resume from where the server got to; measure speed afresh from there
        if (position < this.rateWindowPosition) {
            this.rateWindowStart = now;
            this.rateWindowPosition = position;
        }

        this.position = position;

        if (now - this.rateWindowStart >= 1000) {
            this.rate = (position - this.rateWindowPosition) / ((now - this.rateWindowStart) / 1000);
            this.rateWindowStart = now;
            this.rateWindowPosition = position;
        }

        if (now - this.lastSent >= ProgressIntervalMilliseconds) {
            this.lastSent = now;
            this.flush();
        }
    }

    flush() {
        const percent = this.size > 0 ? Math.floor(this.position / this.size * 100) : 100;

        this.send(percent, this.rate);
    }
}

/** Talks to /api/Upload: fetch for the small JSON calls, XHR for the data (fetch can't report upload progress). */
class BrowserUploadTransport implements UploadTransport {
    cancelled = false;

    private readonly abort = new AbortController();
    private request: XMLHttpRequest | null = null;

    constructor(private readonly file: File) {
    }

    cancel() {
        this.cancelled = true;
        this.request?.abort();
        this.abort.abort();
    }

    async init(storageLocationId: string, objectKey: string): Promise<UploadInitResponse> {
        const response = await fetch(InitRoute, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
                storageLocationId: storageLocationId || null,
                totalSize: this.file.size,
                objectKey: objectKey || null,
            }),
            signal: this.abort.signal,
        });

        if (!response.ok)
            throw new Error(await describeFailure(response));

        return await response.json() as UploadInitResponse;
    }

    write(key: string, offset: number, length: number, onProgress: (position: number) => void): Promise<UploadWriteResult> {
        return new Promise<UploadWriteResult>((resolve, reject) => {
            const request = new XMLHttpRequest();
            let stalled = false;
            let stallTimer = 0;

            const resetStallTimer = () => {
                window.clearTimeout(stallTimer);
                stallTimer = window.setTimeout(() => {
                    stalled = true;
                    request.abort();
                }, StallTimeoutMilliseconds);
            };

            // Where the server says the upload stands, when the request itself didn't say
            const resume = (error: string) => {
                window.clearTimeout(stallTimer);
                this.request = null;

                if (this.cancelled) {
                    reject(new UploadCancelledError());
                    return;
                }

                this.tryGetOffset(key, offset).then(held => resolve({ succeeded: false, offset: held, error }), reject);
            };

            request.upload.addEventListener("progress", e => {
                resetStallTimer();
                onProgress(offset + e.loaded);
            });

            request.addEventListener("load", () => {
                const status = request.status;
                const held = readOffset(request);

                if (status >= 200 && status < 300) {
                    window.clearTimeout(stallTimer);
                    this.request = null;
                    resolve({ succeeded: true, offset: held ?? offset + length });
                } else if (status === 409 && held !== null) {
                    // The server holds a different amount than we assumed; carry on from its figure
                    window.clearTimeout(stallTimer);
                    this.request = null;
                    resolve({ succeeded: false, offset: held, error: request.responseText });
                } else if (status === 409 || isRetryable(status)) {
                    resume(`The server answered ${status}.`);
                } else {
                    window.clearTimeout(stallTimer);
                    this.request = null;
                    reject(new Error(`The upload was refused (${status}): ${request.responseText || request.statusText}`));
                }
            });

            request.addEventListener("error", () => resume("The connection failed."));
            request.addEventListener("timeout", () => resume("The request timed out."));
            request.addEventListener("abort", () => {
                if (stalled)
                    resume("The upload stalled.");
                else
                    resume("Upload cancelled");
            });

            request.open("PUT", `/api/Upload/${key}`);
            request.setRequestHeader(OffsetHeader, offset.toString());
            request.setRequestHeader("Content-Type", "application/octet-stream");

            this.request = request;

            resetStallTimer();

            // A Blob slice is read from disk as it's sent, never loaded into memory
            request.send(this.file.slice(offset, offset + length));
        });
    }

    async getOffset(key: string): Promise<number> {
        const response = await fetch(`/api/Upload/${key}`, { method: "HEAD", signal: this.abort.signal });

        if (!response.ok)
            throw new Error(`The server answered ${response.status}.`);

        const offset = Number(response.headers.get(OffsetHeader));

        if (!Number.isFinite(offset))
            throw new Error("The server didn't report how much of the upload it holds.");

        return offset;
    }

    async complete(key: string, size: number): Promise<string> {
        const response = await fetch(`/api/Upload/${key}/Complete`, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ size }),
            signal: this.abort.signal,
        });

        if (!response.ok)
            throw new Error(`The server didn't accept the finished upload: ${await describeFailure(response)}`);

        const result = await response.json() as { objectKey: string };

        return result.objectKey;
    }

    delay(milliseconds: number): Promise<void> {
        return new Promise(resolve => window.setTimeout(resolve, milliseconds));
    }

    /**
     * getOffset, but if the server can't be reached either, assumes it holds `known` (the start of the
     * failed request, which it had confirmed). If it holds more, the next request is refused with the right
     * offset.
     */
    private async tryGetOffset(key: string, known: number): Promise<number> {
        try {
            return await this.getOffset(key);
        } catch (ex) {
            if (this.cancelled)
                throw new UploadCancelledError();

            return known;
        }
    }
}

function readOffset(request: XMLHttpRequest): number | null {
    const header = request.getResponseHeader(OffsetHeader);

    if (header === null || header === "")
        return null;

    const offset = Number(header);

    return Number.isFinite(offset) ? offset : null;
}

/**
 * Statuses that mean "not like this, not right now" rather than "never": the body was too big for something
 * in between (413), a timeout (408, 504), the server or a proxy failing (5xx).
 */
function isRetryable(status: number): boolean {
    return status === 413 || status === 408 || status === 429 || status === 499 || status >= 500;
}

async function describeFailure(response: Response): Promise<string> {
    const text = await response.text().catch(() => "");

    return text || `${response.status} ${response.statusText}`;
}
