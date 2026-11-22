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
  const response = http.get(`${baseUrl}/v1`, {
    headers: { Accept: 'application/prs.hal-forms+json' },
  });
  check(response, {
    'root returns HTTP 200': (result) => result.status === 200,
    'root advertises its self link': (result) => result.status === 200 && result.json('_links.self.href') === '/v1',
  });
  sleep(0.1);
}
