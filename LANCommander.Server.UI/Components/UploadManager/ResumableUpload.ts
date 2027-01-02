// Sends a file to the server's streaming upload endpoints: the whole file as one request first, then, if
// something in between refuses or cuts that request, the rest in pieces from wherever the server says it
// got to. Mirrors ApiRequestBuilder.UploadFileAsync in the SDK.

export interface UploadInitResponse {
    key: string;
    objectKey: string;
    chunkSize: number;
}

/** The outcome of one PUT: whether it went through, and where the upload stands now. */
export interface UploadWriteResult {
    succeeded: boolean;
    offset: number;
    error?: string;
}

/** The HTTP side of an upload, so the logic here can be exercised without a browser. */
export interface UploadTransport {
    /**
     * Sends bytes [offset, offset + length) of the file. Failures worth retrying (a dropped connection, a
     * stall, a 413/5xx, a 409) resolve with the offset to continue from; anything else rejects.
     */
    write(key: string, offset: number, length: number, onProgress: (position: number) => void): Promise<UploadWriteResult>;

    /** Asks the server how many bytes it holds. Rejects if it can't be reached. */
    getOffset(key: string): Promise<number>;

    /** Checks the size and moves the data into place; resolves with the archive's object key. */
    complete(key: string, size: number): Promise<string>;

    delay(milliseconds: number): Promise<void>;
}

export const MaxAttemptsWithoutProgress = 5;
export const RetryDelayMilliseconds = 1000;

export class UploadCancelledError extends Error {
    constructor() {
        super("Upload cancelled");
    }
}

/**
 * Uploads a file of `size` bytes under an upload already started with Init, and returns the object key
 * it was stored as.
 */
export async function sendFile(
    transport: UploadTransport,
    init: UploadInitResponse,
    size: number,
    fallbackChunkSize: number,
    onProgress: (position: number) => void,
    isCancelled: () => boolean = () => false): Promise<string> {

    const chunkSize = init.chunkSize > 0 ? init.chunkSize : fallbackChunkSize;
    let streaming = true;
    let failures = 0;
    let offset = 0;

    while (offset < size) {
        if (isCancelled())
            throw new UploadCancelledError();

        const length = streaming ? size - offset : Math.min(chunkSize, size - offset);
        const result = await transport.write(init.key, offset, length, onProgress);

        if (result.succeeded && result.offset <= offset)
            throw new Error(`The server accepted ${length} bytes at ${offset} but reports holding ${result.offset}.`);

        if (result.offset > offset) {
            failures = 0;
        } else if (!result.succeeded && !streaming) {
            // A stream that fails is what the pieces are for, so only failed pieces count
            if (++failures >= MaxAttemptsWithoutProgress)
                throw new Error(`The upload stopped making progress at ${offset} of ${size} bytes: ${result.error ?? "unknown error"}`);

            await transport.delay(RetryDelayMilliseconds * Math.pow(2, failures - 1));
        }

        // Streaming didn't get the whole file through; send the rest in pieces
        if (!result.succeeded)
            streaming = false;

        offset = result.offset;
    }

    if (isCancelled())
        throw new UploadCancelledError();

    return await transport.complete(init.key, size);
}
