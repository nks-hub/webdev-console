// A real HTTP server standing in for the daemon, for tests of the transport.

import { createServer, type IncomingHttpHeaders } from 'node:http'
import type { AddressInfo } from 'node:net'

export interface SeenRequest {
  method: string
  url: string
  headers: IncomingHttpHeaders
  body: Buffer
}

export interface Reply {
  status?: number
  contentType?: string
  body?: string | Uint8Array
  /** Close the connection without answering. */
  drop?: boolean
}

export interface TestDaemon {
  port: number
  seen: SeenRequest[]
  close(): Promise<void>
}

export async function startTestDaemon(reply: (req: SeenRequest) => Reply): Promise<TestDaemon> {
  const seen: SeenRequest[] = []
  const server = createServer((req, res) => {
    const chunks: Buffer[] = []
    req.on('data', (c: Buffer) => chunks.push(c))
    req.on('end', () => {
      const request = { method: req.method!, url: req.url!, headers: req.headers, body: Buffer.concat(chunks) }
      seen.push(request)
      const r = reply(request)
      if (r.drop) {
        req.socket.destroy()
        return
      }
      res.writeHead(r.status ?? 200, { 'Content-Type': r.contentType ?? 'application/json' })
      res.end(r.body ?? '{}')
    })
  })
  await new Promise<void>(resolve => server.listen(0, '127.0.0.1', resolve))
  return {
    port: (server.address() as AddressInfo).port,
    seen,
    close: () => new Promise<void>((resolve, reject) => {
      server.close(err => (err ? reject(err) : resolve()))
    }),
  }
}
