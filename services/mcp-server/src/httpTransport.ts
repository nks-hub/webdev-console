// HTTP to the local daemon without a time limit.
//
// Node's built-in fetch gives up when the response headers take longer than
// 300 s. An install, import or backup can take longer; the daemon then sees
// the connection close and cancels work the user has already approved.

import { request } from 'node:http'

export interface HttpRequest {
  method: string
  headers: Record<string, string>
  body?: string | Uint8Array
}

export function sendHttp(url: string, init: HttpRequest): Promise<Response> {
  return new Promise((resolve, reject) => {
    const headers = { ...init.headers }
    if (init.body !== undefined) headers['Content-Length'] = String(Buffer.byteLength(init.body))
    const req = request(url, { method: init.method, headers, agent: false }, res => {
      const chunks: Buffer[] = []
      res.on('data', (chunk: Buffer) => chunks.push(chunk))
      res.on('error', reject)
      res.on('end', () => {
        const status = res.statusCode ?? 502
        const responseHeaders = new Headers()
        const contentType = res.headers['content-type']
        if (contentType) responseHeaders.set('content-type', contentType)
        // The Response constructor refuses a body for these statuses.
        const body = status === 204 || status === 304 ? null : new Uint8Array(Buffer.concat(chunks))
        resolve(new Response(body, { status, headers: responseHeaders }))
      })
    })
    req.on('error', reject)
    req.end(init.body)
  })
}
