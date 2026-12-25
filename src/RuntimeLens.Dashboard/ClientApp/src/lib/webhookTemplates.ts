const SLACK = JSON.stringify(
  {
    text: '*[{{severity}}] {{ruleName}}* (`{{serviceName}}`)',
    blocks: [
      {
        type: 'header',
        text: { type: 'plain_text', text: '[{{severity}}] {{ruleName}}' },
      },
      {
        type: 'section',
        text: { type: 'mrkdwn', text: '*Service:* `{{serviceName}}`  |  *State:* `{{state}}`\n{{message}}' },
      },
      {
        type: 'context',
        elements: [{ type: 'mrkdwn', text: 'Trace: `{{traceId}}` · {{timestampUtc}}' }],
      },
    ],
  },
  null,
  2
);

// Teams workflows expect an adaptive card in this envelope.
const TEAMS = JSON.stringify(
  {
    type: 'message',
    attachments: [
      {
        contentType: 'application/vnd.microsoft.card.adaptive',
        contentUrl: null,
        content: {
          $schema: 'http://adaptivecards.io/schemas/adaptive-card.json',
          type: 'AdaptiveCard',
          version: '1.5',
          body: [
            {
              type: 'TextBlock',
              text: '[{{severity}}] {{ruleName}}',
              weight: 'Bolder',
              size: 'Medium',
              wrap: true,
            },
            {
              type: 'FactSet',
              facts: [
                { title: 'Service', value: '{{serviceName}}' },
                { title: 'State', value: '{{state}}' },
                { title: 'Trace ID', value: '{{traceId}}' },
                { title: 'UTC', value: '{{timestampUtc}}' },
              ],
            },
            {
              type: 'TextBlock',
              text: '{{message}}',
              wrap: true,
            },
          ],
        },
      },
    ],
  },
  null,
  2
);

const DISCORD = `{
  "embeds": [
    {
      "title": "[{{severity}}] {{ruleName}}",
      "description": "{{message}}",
      "color": {{severityColorInt}},
      "fields": [
        { "name": "Service", "value": "{{serviceName}}", "inline": true },
        { "name": "State", "value": "{{state}}", "inline": true },
        { "name": "Trace ID", "value": "{{traceId}}", "inline": false }
      ],
      "timestamp": "{{timestampUtc}}"
    }
  ]
}`;

/** Payloads for popular receivers. The placeholders are filled in on the server. */
export const WEBHOOK_TEMPLATES = [
  { id: 'default', label: 'JSON', content: '' },
  { id: 'slack', label: 'Slack', content: SLACK },
  { id: 'teams', label: 'Microsoft Teams', content: TEAMS },
  { id: 'discord', label: 'Discord', content: DISCORD },
];
