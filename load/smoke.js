import http from 'k6/http';
import { check, sleep } from 'k6';

export const options = {
  vus: 10,
  duration: '20s',
  thresholds: {
    http_req_failed: ['rate==0'],
    http_req_duration: ['p(95)<100'],
    'http_req_duration{name:ranking}': ['p(95)<100'],
    'http_req_duration{name:repository}': ['p(95)<100'],
    'http_req_duration{name:star-history}': ['p(95)<100'],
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

  // The ranking needs a publication: run the local stack with --seed-repositories.
  const rankingResponse = http.get(`${baseUrl}/v1/rankings/week?limit=100`, {
    headers,
    tags: { name: 'ranking' },
  });
  check(rankingResponse, {
    'ranking returns HTTP 200': (result) => result.status === 200,
    'ranking advertises its self link': (result) =>
      result.status === 200 &&
      result.json('_links.self.href') === '/v1/rankings/week?limit=100',
    'ranking embeds its entries': (result) =>
      result.status === 200 && result.json('_embedded.entries.#') > 0,
  });

  const repositoryHref =
    rankingResponse.status === 200
      ? rankingResponse.json('_embedded.entries.0._embedded.repository._links.self.href')
      : null;
  if (repositoryHref) {
    const repositoryResponse = http.get(`${baseUrl}${repositoryHref}`, {
      headers,
      tags: { name: 'repository' },
    });
    check(repositoryResponse, {
      'repository returns HTTP 200': (result) => result.status === 200,
      'repository advertises its self link': (result) =>
        result.status === 200 && result.json('_links.self.href') === repositoryHref,
    });

    const starHistoryHref =
      repositoryResponse.status === 200 ? repositoryResponse.json('_links.starHistory.href') : null;
    const starHistoryResponse = http.get(`${baseUrl}${starHistoryHref}`, {
      headers,
      tags: { name: 'star-history' },
    });
    check(starHistoryResponse, {
      'star history returns HTTP 200': (result) => result.status === 200,
      'star history lists its points': (result) =>
        result.status === 200 && result.json('points.#') > 0,
    });
  }

  sleep(0.1);
}
