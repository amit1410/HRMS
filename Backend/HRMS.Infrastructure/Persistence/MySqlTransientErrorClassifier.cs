using HRMS.Application.Abstractions;
using MySql.Data.MySqlClient;

namespace HRMS.Infrastructure.Persistence;

/// <summary>Classifies MySQL failures that callers can retry after restoring their transaction boundary.</summary>
public sealed class MySqlTransientErrorClassifier : ILeaveRequestSubmissionDeadlockClassifier, IDatabaseTransientErrorClassifier
{
    public bool IsDeadlock(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is MySqlException mySqlException && mySqlException.Number is 1213 or 40001)
                return true;
        }

        return false;
    }

    public bool IsCommandTimeout(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is MySqlException { Number: 1205 or 3024 })
                return true;
        return false;
    }
}
