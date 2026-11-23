import http from 'k6/http';
import { check, sleep } from 'k6';

export const options = {
  vus: 10,
  duration: '20s',
  thresholds: {
    http_req_failed: ['rate==0'],
    http_req_duration: ['p(95)<100'],
    checks: ['rate==1'],
  },
};

export default function () {
  const baseUrl = __ENV.API_URL || 'http://localhost:18081';
  const headers = { Accept: 'application/prs.hal-forms+json' };

  const rootResponse = http.get(`${baseUrl}/v1`, { headers });
  check(rootResponse, {
    'root returns HTTP 200': (result) => result.status === 200,
    'root advertises its self link': (result) =>
      result.status === 200 && result.json('_links.self.href') === '/v1',
  });

  const feedResponse = http.get(`${baseUrl}/v1/feed/items?limit=20`, { headers });
  check(feedResponse, {
    'feed items returns HTTP 200': (result) => result.status === 200,
    'feed items advertises its self link': (result) =>
      result.status === 200 &&
      result.json('_links.self.href') === '/v1/feed/items?limit=20',
  });

  sleep(0.1);
}
