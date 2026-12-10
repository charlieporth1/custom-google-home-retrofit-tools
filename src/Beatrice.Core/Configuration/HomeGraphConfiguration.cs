namespace Beatrice.Configuration
{
    public class HomeGraphConfiguration
    {
        /// <summary>
        /// Path to the Google Cloud Service Account JSON key file used to call
        /// HomeGraph devices:reportStateAndNotification. Leave empty to disable
        /// proactive Report State calls.
        /// </summary>
        public string ServiceAccountKeyPath { get; set; }
    }
}
